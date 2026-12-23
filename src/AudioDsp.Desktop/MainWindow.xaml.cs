using AudioDsp.Core;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace AudioDsp.Desktop;

public partial class MainWindow : Window
{
    private readonly EngineHost host = new();
    private readonly PhonePanel phone = new();
    private readonly List<RouteTile> tiles = [];
    private readonly DispatcherTimer ticker = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer writer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly EventWaitHandle activation = new(false, EventResetMode.AutoReset, @"Local\AudioDSP.Show.8F1D0CF9");
    private readonly RegisteredWaitHandle activationWait;
    private readonly Forms.NotifyIcon tray;
    private DeviceInfo[]? devices;
    private DeviceInfo[]? systemDevices;
    private DeviceInfo? phoneDevice;
    private event Action? DevicesChanged;
    private EngineSettings settings = new();
    private bool loading = true;
    private bool ready;
    private bool busy;
    private bool running;
    private bool closing;
    private bool closeToTray;
    private bool autoEngine;
    private int selected;
    private int page;
    private string preset = "当前工作区";
    private long noticeUntil;
    private string? inputError;
    private OutputSettings Current => settings.Outputs[selected];
    private DeviceInfo[] Available => devices ?? [];
    private DeviceInfo? CurrentSource => Available.FirstOrDefault(device => device.Id == settings.InputId);
    private sealed record Choice(string Id, string Name, string Display, bool Input = false)
    {
        public override string ToString() => Display;
    }

    public MainWindow()
    {
        InitializeComponent();
        App.DarkTitle(this);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        if (SystemParameters.WorkArea.Height < 830 || SystemParameters.WorkArea.Width < 1200)
            WindowState = WindowState.Maximized;
        IsEnabled = false;
        activationWait = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => Dispatcher.InvokeAsync(RestoreWindow), null, Timeout.Infinite, false);
        tray = CreateTray();
        phone.Changed += PhoneChanged;
        Plot.CrossoverMoved += SetCrossover;
        ticker.Tick += Tick;
        writer.Tick += (_, _) => SaveSession();
        PreviewKeyDown += Shortcuts;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized && tray.Visible) Hide(); };
        ticker.Start();
    }

    private Forms.NotifyIcon CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 AudioDSP", null, (_, _) => Dispatcher.InvokeAsync(RestoreWindow));
        menu.Items.Add("开始 / 停止输出", null, (_, _) => Dispatcher.InvokeAsync(async () => await SwitchEngine()));
        menu.Items.Add("全局静音 / 取消静音", null, (_, _) => Dispatcher.InvokeAsync(SwitchMute));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatcher.InvokeAsync(() => { closing = true; Close(); }));
        var icon = new Forms.NotifyIcon
        {
            Text = "AudioDSP",
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => Dispatcher.InvokeAsync(RestoreWindow);
        return icon;
    }

    private void RestoreWindow()
    {
        if (closing) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void MasterHeaderResized(object sender, SizeChangedEventArgs args)
    {
        MasterTag.Visibility = args.NewSize.Width < 327 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ResetSplit(object sender, MouseButtonEventArgs args)
    {
        if (sender is GridSplitter { ResizeDirection: GridResizeDirection.Rows })
        {
            PlotRow.Height = new GridLength(1, GridUnitType.Star);
            OutputRow.Height = new GridLength(1.22, GridUnitType.Star);
        }
        else
        {
            RoutesColumn.Width = new GridLength(0.335, GridUnitType.Star);
            EditorColumn.Width = new GridLength(0.665, GridUnitType.Star);
        }
        args.Handled = true;
    }

    private void InitializeSession()
    {
        Session? saved = null;
        try { saved = SettingsStore.Load(); }
        catch (Exception error) { Notify($"上次的设置无法载入，已使用默认设置。{error.Message}", true); }
        settings = saved?.Settings ?? Routing.Initial(Available);
        closeToTray = saved?.CloseToTray ?? false;
        autoEngine = saved?.StartEngine ?? false;
        preset = saved?.Preset ?? preset;
        ready = true;
        loading = false;
        IsEnabled = true;
        Rebuild();
        if (autoEngine && (settings.Loopback || CurrentSource is { } source && Routing.IsCable(source)))
            _ = SwitchEngine();
    }

    private void Tick(object? sender, EventArgs args)
    {
        if (host.Devices is { } active && !ReferenceEquals(active, systemDevices))
        {
            systemDevices = active;
            RefreshAvailable();
        }
        if (!ready) return;
        if (running && !busy && settings.InputId == Routing.PhoneId && phone.Connected?.LiveActive != true)
            _ = StopPhoneOutput();
        var status = host.Status;
        RefreshSourceVolume();
        if (running && !busy && !status.Running && inputError is null)
        {
            inputError = status.Message;
            Notify($"引擎未在运行 · {status.Message}", true);
        }
        int activeCount = status.Routes.Count(route => route.Active);
        if (!busy)
        {
            bool live = running && status.Running && activeCount > 0;
            bool muted = Routing.Master(settings, TrackedVolume).Muted;
            RunState.Text = !running ? "待机" : muted ? "已静音" : live ? $"运行中 · {activeCount} 路" : "等待设备";
            RunState.Foreground = StatusLight.Fill = BrushFor(!running ? "Dim" : muted || !live ? "Amber" : "Accent");
            Run.Content = running ? "停止输出" : "开始输出";
            Run.Background = BrushFor(running ? "Raised" : "Accent");
            Run.Foreground = BrushFor(running ? "Text" : "Base");
            Source.IsEnabled = !running;
            UseCable.IsEnabled = !running;
        }
        DisplayMeters(running && status.Running ? status.InputPeak :
            settings.InputId == Routing.PhoneId ? phone.Connected?.Status.Peak : null, running ? status.Routes : []);
        if (page == 1)
            UpdateRealtimeSpectrum(status);
        if (page == 2)
            UpdateDiagnostics(status);
        if (Environment.TickCount64 < noticeUntil) return;
        var problem = status.Routes.FirstOrDefault(route => !route.Active && settings.Outputs.Any(output => output.Id == route.Id && output.Enabled));
        bool clipped = status.Routes.Any(route => route.Clipped);
        bool unavailable = settings.VolumeMode != VolumeMode.Manual && TrackedVolume == null;
        string info = host.DeviceError ?? (running && status.SampleRate == 0 ? status.Message :
            unavailable ? "无法读取指定的 Windows 音量，跟随输出已静音。点击「Windows」重新选择来源，或取消跟随。" :
            running && problem != null ? problem.Message :
            running && clipped ? "输出已触发峰值限幅。请降低软件增益，检查「设备音量」和音箱旋钮。" :
            running && activeCount == 0 ? status.Message :
            settings.InputId == Routing.PhoneId ? CurrentSource == null ? "手机麦克风离线。请点击「手机麦克风」连接。" :
                running ? status.Message : "手机麦克风已连接。开始输出前请降低音量，建议使用耳机避免啸叫。" :
            CurrentSource == null ? "输入设备离线，请检查连接或重新选择。" :
            settings.Loopback ? "系统回采保留源设备原声。要让每路都经过处理，请选择虚拟线录音端。" :
            Routing.IsCable(CurrentSource) ? "虚拟声卡已连接。播放器选 CABLE Input，AudioDSP 接收 CABLE Output。" :
            "正在使用录音端。请关闭系统侦听，避免重复播放。");
        SetNotice(info, host.DeviceError != null || unavailable || running && (problem != null || clipped) || CurrentSource == null);
    }

    private void DisplayMeters(double? inputPeak, RouteStatus[] routes)
    {
        if (inputPeak.HasValue) InputMeter.SetPeak(inputPeak.Value);
        else InputMeter.Reset();
        InputPeak.Text = PeakMeter.Reading(inputPeak);
        InputPeak.Foreground = BrushFor(inputPeak >= 1 ? "Red" : inputPeak >= 0.5 ? "Amber" : inputPeak > 0 ? "Accent" : "Dim");
        for (int index = 0; index < tiles.Count; index++)
        {
            string id = settings.Outputs[index].Id;
            tiles[index].ShowStatus(routes.FirstOrDefault(route => route.Id == id));
        }
    }

    private void SetNotice(string text, bool warning)
    {
        Notice.Text = text;
        Notice.ToolTip = text;
        Notice.Foreground = BrushFor(warning ? "Amber" : "Dim");
    }

    private void Notify(string text, bool warning = false)
    {
        noticeUntil = Environment.TickCount64 + (warning ? 8500 : 4000);
        SetNotice(text, warning);
        if (warning) SettingsStore.Log(text);
    }

    private Brush BrushFor(string resource) => (Brush)FindResource(resource);

    private void Rebuild()
    {
        loading = true;
        selected = Math.Clamp(selected, 0, settings.Outputs.Length - 1);
        PresetName.Text = preset;
        var sources = Available.OrderByDescending(Routing.IsCable).ThenByDescending(device => device.Id == Routing.PhoneId).ThenBy(device => device.IsInput)
            .ThenByDescending(device => device.IsDefault)
            .Select(device => new Choice(device.Id, device.Name, $"{(device.Id == Routing.PhoneId ? "局域网" : Routing.IsCable(device) ? "虚拟声卡" : device.IsInput ? "录音端" : "回采")}  ·  {device.Name}{(device.IsDefault ? "  [默认]" : "")}", device.IsInput))
            .ToList();
        FillSelector(Source, sources, settings.InputId, settings.InputName);
        Source.IsEnabled = !running && !busy;
        var input = CurrentSource;
        UseCable.Visibility = Available.Any(Routing.IsCable) && (input == null || !Routing.IsCable(input))
            ? Visibility.Visible : Visibility.Collapsed;
        UseCable.IsEnabled = Source.IsEnabled;
        InputFormat.Text = input == null ? "未连接" : $"{input.SampleRate / 1000d:0.#} kHz · {input.Channels} ch";
        UpdateNoiseButton();
        Master.Value = settings.MasterDb;
        BindSourceVolume();
        Loudness.IsChecked = settings.Loudness;
        Panic.IsChecked = settings.Muted;
        Mirror.IsChecked = settings.Mode == RoutingMode.Mirror;
        Crossover.IsChecked = settings.Mode == RoutingMode.Crossover;
        Custom.IsChecked = settings.Mode == RoutingMode.Custom;
        BottomInfo.Text = $"WASAPI   ·   缓冲 {settings.BufferMs} ms";
        RouteCount.Text = $"{settings.Outputs.Count(output => output.Enabled)}/{settings.Outputs.Length}";
        Routes.Children.Clear();
        tiles.Clear();
        for (int index = 0; index < settings.Outputs.Length; index++)
        {
            int slot = index;
            var output = settings.Outputs[slot];
            var tile = new RouteTile(output, slot, () => SelectRoute(slot), enabled =>
            {
                var routes = settings.Outputs.ToArray();
                routes[slot] = routes[slot] with { Enabled = enabled, Solo = enabled && routes[slot].Solo };
                Commit(settings with { Outputs = routes }, true);
            });
            tiles.Add(tile);
            Routes.Children.Add(tile);
        }
        SelectRoute(selected);
        loading = false;
    }

    private void BuildLegend()
    {
        Legend.Children.Clear();
        const int limit = 4;
        bool solo = settings.Outputs.Any(output => output.Enabled && output.Solo);
        for (int index = 0; index < Math.Min(limit, settings.Outputs.Length); index++)
        {
            int slot = index == limit - 1 ? Math.Max(selected, index) : index;
            var output = settings.Outputs[slot];
            var color = ResponsePlot.ColorFor(slot);
            var label = new DockPanel();
            label.Children.Add(new Border
            {
                Background = color, Width = 12, Height = slot == selected ? 3 : 2, Margin = new Thickness(0, 0, 4, 0)
            });
            label.Children.Add(new TextBlock
            {
                Text = output.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = slot == selected ? color : BrushFor("Text")
            });
            var button = new Button
            {
                Style = (Style)FindResource("ToolButton"), Content = label, ToolTip = $"选择 {output.Name}  ·  {output.DeviceName}",
                Padding = new Thickness(4, 2, 4, 2), MaxWidth = 104, MinHeight = 24,
                Opacity = output.Enabled && !output.Muted && (!solo || output.Solo) ? 1 : 0.6,
                Background = slot == selected ? BrushFor("Field") : Brushes.Transparent
            };
            button.Click += (_, _) =>
            {
                SelectRoute(slot);
                tiles[slot].BringIntoView();
            };
            Legend.Children.Add(button);
        }
        if (tiles.Count > limit)
            Legend.Children.Add(new TextBlock
            {
                Text = $"+{tiles.Count - limit}", Style = (Style)FindResource("Readout"), Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "其余通道可在输出设备列表中选择"
            });
    }

    private static void FillSelector(ComboBox control, List<Choice> choices, string id, string name)
    {
        if (choices.All(choice => choice.Id != id))
            choices.Insert(0, new Choice(id, name, id.Length == 0 ? "请选择设备" : $"[离线] {name}"));
        control.ItemsSource = choices;
        control.SelectedItem = choices.First(choice => choice.Id == id);
        control.ToolTip = control.SelectedItem.ToString();
    }

    private void SelectRoute(int index)
    {
        bool wasLoading = loading;
        loading = true;
        selected = index;
        var route = Current;
        var color = ResponsePlot.ColorFor(index);
        RouteStripe.Background = RouteIndex.Foreground = FilterPage.BorderBrush = EqPage.BorderBrush = SyncPage.BorderBrush = color;
        RouteIndex.Text = $"OUT {index + 1:00}";
        RouteName.Text = route.Name;
        var targets = Available.Where(device => Routing.CanOutput(settings, device))
            .Select(device => new Choice(device.Id, device.Name, $"{(device.IsUsb ? "USB  ·  " : "")}{device.Name}  ·  {device.SampleRate / 1000d:0.#} kHz"))
            .ToList();
        FillSelector(Destination, targets, route.DeviceId, route.DeviceName);
        OutputVolume.BindDevice(targets.FirstOrDefault(choice => choice.Id == route.DeviceId)?.Id);
        Remove.IsEnabled = settings.Outputs.Length > 1;
        MoveUp.IsEnabled = index > 0 && !running;
        MoveDown.IsEnabled = index < settings.Outputs.Length - 1 && !running;
        RouteMute.IsChecked = route.Muted;
        RouteSolo.IsChecked = route.Solo;
        RouteSolo.IsEnabled = route.Enabled;
        RouteInvert.IsChecked = route.Invert;
        BuildLegend();
        UpdateTiles();
        BuildEditor();
        loading = wasLoading;
        RefreshPlot();
    }

    private void UpdateTiles()
    {
        for (int index = 0; index < tiles.Count; index++)
        {
            var output = settings.Outputs[index];
            tiles[index].Update(output, selected == index, Available.FirstOrDefault(device => device.Id == output.DeviceId));
        }
    }

    private void RefreshPlot()
    {
        Plot.Refresh(settings, selected, ShowSum.IsChecked == true, Available);
    }

    private bool Commit(EngineSettings next, bool rebuild = false)
    {
        try
        {
            Routing.Validate(next, running);
            settings = next;
            BottomInfo.Text = $"WASAPI   ·   缓冲 {settings.BufferMs} ms";
            if (running) host.Apply(next);
            if (rebuild)
                Rebuild();
            else
            {
                UpdateTiles();
                RefreshPlot();
            }
            ScheduleSave();
            return true;
        }
        catch (InvalidDataException error)
        {
            Notify(error.Message, true);
            Rebuild();
            return false;
        }
    }

    private void UpdateCurrent(OutputSettings route, bool rebuild = false, bool custom = false)
    {
        var outputs = settings.Outputs.ToArray();
        outputs[selected] = route;
        Commit(settings with { Outputs = outputs, Mode = custom ? RoutingMode.Custom : settings.Mode }, rebuild);
    }

    private void RefreshDevices(object sender, RoutedEventArgs args)
    {
        host.RequestRefresh();
        Notify("正在重新扫描系统音频端点…");
    }

    private void UseCableClicked(object sender, RoutedEventArgs args)
    {
        if (!running && !busy && Available.FirstOrDefault(Routing.IsCable) is { } cable)
            Source.SelectedItem = Source.Items.Cast<Choice>().First(choice => choice.Id == cable.Id);
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (loading || running || Source.SelectedItem is not Choice source || source.Id == settings.InputId) return;
        var outputs = settings.Outputs.Select(output => output.DeviceId == source.Id
            ? output with { DeviceId = "", DeviceName = "", Enabled = false, Solo = false }
            : output).ToArray();
        if (outputs.Any(output => output.DeviceId.Length == 0))
            Notify("与新音源冲突的输出已停用，请为该路选择其他设备。", true);
        Commit(settings with
        {
            InputId = source.Id, InputName = source.Name, Loopback = !source.Input, Outputs = outputs,
            Noise = null, VolumeSourceId = "", VolumeMode = VolumeMode.Manual
        }, true);
    }

    private void DestinationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (loading || Destination.SelectedItem is not Choice choice || choice.Id == Current.DeviceId) return;
        if (settings.Outputs.Any(route => route.Id != Current.Id && route.DeviceId == choice.Id && route.Enabled))
        {
            Notify("该设备已在另一路启用。请先停用或更换那一路。", true);
            SelectRoute(selected);
            return;
        }
        UpdateCurrent(Current with { DeviceId = choice.Id, DeviceName = choice.Name }, true);
    }

    private void RouteNameChanged(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (loading || !ready) return;
        string label = RouteName.Text.Trim();
        if (label.Length == 0) RouteName.Text = Current.Name;
        else if (Current.Name != label) UpdateCurrent(Current with { Name = label }, true);
    }

    private void RouteNameKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter) Keyboard.ClearFocus();
    }

    private void AddRoute(object sender, RoutedEventArgs args)
    {
        var device = Available.FirstOrDefault(device => Routing.CanOutput(settings, device) &&
            settings.Outputs.All(output => output.DeviceId != device.Id));
        if (device == null)
        {
            Notify("没有空闲的物理输出。连接新设备后可重新扫描。", true);
            return;
        }
        int next = settings.Outputs.Length;
        var output = Routing.NewOutput(device, next) with { Enabled = !running };
        if (Commit(settings with { Outputs = [.. settings.Outputs, output] }, true))
        {
            SelectRoute(next);
            tiles[next].BringIntoView();
            if (running) Notify("已添加新输出，请勾选后启用。");
        }
    }

    private void RemoveRoute(object sender, RoutedEventArgs args)
    {
        if (settings.Outputs.Length < 2) return;
        string removedId = Current.Id;
        var mode = settings.Mode == RoutingMode.Crossover && selected < 2 ? RoutingMode.Custom : settings.Mode;
        if (Commit(settings with { Outputs = settings.Outputs.Where(route => route.Id != removedId).ToArray(), Mode = mode }, true))
            foreach (var key in sweepTraces.Keys.Where(key => key.RouteId == removedId).ToArray())
                sweepTraces.Remove(key);
    }

    private void MoveRoute(object sender, RoutedEventArgs args)
    {
        int next = selected + (sender == MoveUp ? -1 : 1);
        if (running || busy || next < 0 || next >= settings.Outputs.Length) return;
        var ordered = settings.Outputs.ToArray();
        (ordered[next], ordered[selected]) = (ordered[selected], ordered[next]);
        var config = settings with { Outputs = ordered };
        if (settings.Mode == RoutingMode.Crossover)
        {
            config = config with { Mode = RoutingMode.Custom };
            Notify("已保留各设备的分频设置。点击「2.1 联动」可按新顺序重新分配主箱和低音。");
        }
        selected = next;
        Commit(config, true);
        tiles[selected].BringIntoView();
    }

    private void RouteSwitch(object sender, RoutedEventArgs args)
    {
        UpdateCurrent(Current with { Muted = RouteMute.IsChecked == true, Solo = RouteSolo.IsChecked == true, Invert = RouteInvert.IsChecked == true });
        BuildLegend();
    }

    private void MasterChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (loading || !ready) return;
        settings = settings with { MasterDb = Master.Value };
        RefreshSourceVolume(true);
        if (running) host.Apply(settings);
        ScheduleSave();
    }

    private void ModeClicked(object sender, RoutedEventArgs args)
    {
        var mode = sender == Mirror ? RoutingMode.Mirror : sender == Crossover ? RoutingMode.Crossover : RoutingMode.Custom;
        try
        {
            if (mode == RoutingMode.Crossover)
            {
                if (settings.Outputs.Length < 2) throw new InvalidDataException("请先添加第二路输出。");
                selected = 0;
                page = 0;
                ShowSum.IsChecked = true;
                Notify("第一路主箱高通，第二路低音低通。拖动图表调整分频点，额外输出保持原样。");
            }
            Commit(Routing.SetMode(settings, mode), true);
        }
        catch (InvalidDataException error)
        {
            Rebuild();
            Notify(error.Message, true);
        }
    }

    private void ShowSumChanged(object sender, RoutedEventArgs args) => RefreshPlot();
    private void ToggleLoudness(object sender, RoutedEventArgs args)
    {
        if (Commit(settings with { Loudness = Loudness.IsChecked == true }))
            Notify(settings.Loudness ? "已增强轻声段，最多提升 9 dB。强信号自动回落，校准音量保持不变。" : "已关闭响度增强。");
    }

    private void ToggleMasterMute(object sender, RoutedEventArgs args) => SwitchMute();

    private void SwitchMute()
    {
        if (!ready || OwnedWindows.Count != 0) return;
        settings = settings with { Muted = !settings.Muted };
        Panic.IsChecked = settings.Muted;
        RefreshSourceVolume(true);
        if (running) host.Apply(settings);
        ScheduleSave();
    }

    private async void RunClicked(object sender, RoutedEventArgs args) => await SwitchEngine();

    private async Task SwitchEngine()
    {
        if (busy || !ready || closing || !IsEnabled || OwnedWindows.Count != 0) return;
        busy = true;
        Run.IsEnabled = Source.IsEnabled = UseCable.IsEnabled = AddUsb.IsEnabled = false;
        inputError = null;
        try
        {
            if (running)
            {
                RunState.Text = "停止中";
                running = false;
                await host.StopAsync();
                if (CableIsDefault()) Notify("虚拟线仍是系统默认输出。需要直接播放时，请将 Windows 输出切回扬声器。", true);
            }
            else
            {
                Routing.Validate(settings, true);
                if (CurrentSource == null) throw new InvalidDataException("输入设备离线，请连接设备后重试。");
                if (CurrentSource.IsInput == settings.Loopback)
                    throw new InvalidDataException("音源方向与设备不匹配，请重新选择音源。");
                if (!settings.Loopback && !Routing.IsCable(CurrentSource) &&
                    MessageBox.Show(this, $"即将监听录音端「{CurrentSource.Name}」并发送到物理输出。麦克风靠近音箱可能产生啸叫，建议先降低音量。是否继续？",
                    "确认监听录音端", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                RunState.Text = "启动中";
                var initial = settings;
                await host.StartAsync(initial, initial.InputId == Routing.PhoneId ? phone.Connected : null);
                running = true;
                if (initial != settings) host.Apply(settings);
                noticeUntil = 0;
            }
        }
        catch (Exception error)
        {
            running = false;
            Notify(error.Message, true);
            if (!closing) await StopAfterFailure();
        }
        finally
        {
            busy = false;
            Run.IsEnabled = AddUsb.IsEnabled = true;
            Source.IsEnabled = UseCable.IsEnabled = !running;
            MoveUp.IsEnabled = selected > 0 && !running;
            MoveDown.IsEnabled = selected < settings.Outputs.Length - 1 && !running;
            if (page == 2) BuildEditor();
        }
    }

    private async Task StopAfterFailure()
    {
        try { await host.StopAsync(); } catch (Exception error) { SettingsStore.Log(error.Message); }
    }

    private bool CableIsDefault() => Available.Any(device => !device.IsInput && device.IsDefault &&
        (device.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) || device.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase)));

    private void Shortcuts(object sender, KeyEventArgs args)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || args.IsRepeat) return;
        if (args.Key == Key.M) SwitchMute();
        else if (args.Key == Key.Enter) _ = SwitchEngine();
        else if (args.Key == Key.S) SavePreset(sender, args);
        else return;
        args.Handled = true;
    }

    private void ScheduleSave()
    {
        writer.Stop();
        writer.Start();
    }

    private void SaveSession()
    {
        writer.Stop();
        if (!ready) return;
        try { SettingsStore.Save(new Session(settings, closeToTray, autoEngine, preset)); }
        catch (Exception error) { Notify($"设置无法保存 · {error.Message}", true); }
    }

    protected override void OnClosing(CancelEventArgs args)
    {
        if (!closing && closeToTray)
        {
            args.Cancel = true;
            Hide();
            return;
        }
        if (running && CableIsDefault() && MessageBox.Show(this, "Windows 正在向虚拟线播放。退出后需手动切回物理设备才能听到声音。确认退出？",
            "退出 AudioDSP", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
        {
            args.Cancel = true;
            closing = false;
            return;
        }
        closing = true;
        ticker.Stop();
        OutputVolume.BindDevice(null);
        SaveSession();
        activationWait.Unregister(null);
        activation.Dispose();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        host.Dispose();
        phone.Changed -= PhoneChanged;
        phone.Shutdown();
        base.OnClosing(args);
    }
}
