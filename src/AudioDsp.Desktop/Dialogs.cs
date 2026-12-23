using AudioDsp.Audio;
using AudioDsp.Core;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace AudioDsp.Desktop;

internal sealed class ToolWindow : Window
{
    internal readonly StackPanel Body = new() { Margin = new Thickness(16, 2, 16, 12) };
    private readonly WrapPanel actions = new() { HorizontalAlignment = HorizontalAlignment.Right };

    internal ToolWindow(Window owner, string heading, double width = 540)
    {
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource("Surface");
        Title = $"AudioDSP  ·  {heading}";
        Width = Math.Min(width, SystemParameters.WorkArea.Width - 16);
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        var panel = new DockPanel();
        var title = new Border
        {
            Style = (Style)FindResource("StripHeader"), Padding = new Thickness(16, 10, 16, 10),
            Child = new Border
            {
                BorderBrush = (System.Windows.Media.Brush)FindResource("Accent"), BorderThickness = new Thickness(3, 0, 0, 0),
                Padding = new Thickness(10, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = heading, FontSize = 16, FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = heading
                }
            }
        };
        DockPanel.SetDock(title, Dock.Top);
        panel.Children.Add(title);
        var footer = new Border
        {
            Style = (Style)FindResource("StripHeader"), Background = (System.Windows.Media.Brush)FindResource("Panel"),
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(9, 6, 16, 9), Child = actions
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        panel.Children.Add(new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = panel;
        App.DarkTitle(this);
    }

    internal TextBlock Note(string text, string color = "Dim")
    {
        var note = new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource(color),
            Margin = new Thickness(0, 8, 0, 3), LineHeight = 20,
            FontWeight = color == "Text" ? FontWeights.SemiBold : FontWeights.Normal
        };
        Body.Children.Add(note);
        return note;
    }

    internal CheckBox Option(string text, bool enabled)
    {
        var control = new CheckBox { Content = text, IsChecked = enabled, Margin = new Thickness(0, 15, 0, 0) };
        Body.Children.Add(control);
        return control;
    }

    internal Button ActionButton(string text, RoutedEventHandler? click = null, bool primary = false)
    {
        var button = new Button { Content = text, Margin = new Thickness(7, 3, 0, 0), MinWidth = 76 };
        if (primary) button.Style = (Style)FindResource("Primary");
        if (click != null) button.Click += click;
        actions.Children.Add(button);
        return button;
    }
}

public partial class MainWindow
{
    private void OpenUsbOutputs(object sender, RoutedEventArgs args)
    {
        if (!ready || busy) return;
        var dialog = new ToolWindow(this, "添加 USB 输出", 530);
        var summary = dialog.Note("", "Accent");
        var list = new StackPanel();
        dialog.Body.Children.Add(list);
        dialog.Note("新输出使用全频立体声。重新启用已有通道会保留分频、延迟、增益和静音设置。");
        if (running)
            dialog.Note("当前正在播放，确认后将立即启用所选设备。请先调低硬件音量。", "Amber");

        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        dialog.ActionButton("重新扫描", (_, _) => host.RequestRefresh());
        dialog.ActionButton("取消", (_, _) => dialog.Close());
        var confirm = dialog.ActionButton("添加并启用", (_, _) =>
        {
            var selectedDevices = Available.Where(device => chosen.Contains(device.Id) &&
                device.IsUsb && Routing.CanOutput(settings, device)).ToArray();
            if (selectedDevices.Length == 0) return;
            var next = Routing.EnableUsbOutputs(settings, selectedDevices);
            if (!Commit(next, true)) return;
            int index = Array.FindIndex(settings.Outputs, output => output.Enabled &&
                StringComparer.OrdinalIgnoreCase.Equals(output.DeviceId, selectedDevices[0].Id));
            SelectRoute(index);
            tiles[index].BringIntoView();
            dialog.Close();
            Notify($"已启用 {selectedDevices.Length} 路 USB 输出。");
        }, true);

        void RefreshList()
        {
            var connected = Available.Where(device => !device.IsInput && device.IsUsb)
                .OrderBy(device => device.Name).ToArray();
            list.Children.Clear();
            var availableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in connected)
            {
                var existing = settings.Outputs.OrderByDescending(output => output.Enabled)
                    .FirstOrDefault(output => StringComparer.OrdinalIgnoreCase.Equals(output.DeviceId, device.Id));
                bool blocked = !Routing.CanOutput(settings, device);
                bool selectable = !blocked && existing?.Enabled != true;
                if (selectable) availableIds.Add(device.Id);
                string state = blocked ? "正在回采，无法输出" : existing == null ? "新增通道" :
                    $"{existing.Name}  ·  {(existing.Enabled ? "已启用" : "已停用")}";
                string format = device.SampleRate > 0 ? $"{device.SampleRate / 1000d:0.#} kHz  ·  {device.Channels} ch" : "格式未知";
                var label = new StackPanel { Width = 400 };
                label.Children.Add(new TextBlock { Text = device.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                label.Children.Add(new TextBlock { Text = $"{format}    ·    {state}", Style = (Style)FindResource("Caption"),
                    Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
                var option = new CheckBox
                {
                    Content = label, IsEnabled = selectable, IsChecked = existing?.Enabled == true || chosen.Contains(device.Id),
                    Margin = new Thickness(0, 14, 0, 2), ToolTip = device.Id, Tag = device.Id
                };
                option.Click += (_, _) =>
                {
                    if (option.IsChecked == true) chosen.Add(device.Id);
                    else chosen.Remove(device.Id);
                    confirm.IsEnabled = chosen.Count > 0;
                };
                list.Children.Add(option);
            }
            chosen.IntersectWith(availableIds);
            confirm.IsEnabled = chosen.Count > 0;
            summary.Text = connected.Length == 0
                ? "未发现 USB 播放设备。连接后列表会自动更新，也可在主窗口的设备列表中手动选择。"
                : $"已连接 {connected.Length} 台，{availableIds.Count} 台可选。支持多选。";
        }

        DevicesChanged += RefreshList;
        try
        {
            RefreshList();
            host.RequestRefresh();
            dialog.ShowDialog();
        }
        finally { DevicesChanged -= RefreshList; }
    }

    private void SavePreset(object sender, RoutedEventArgs args)
    {
        if (!ready) return;
        try
        {
            Directory.CreateDirectory(SettingsStore.Presets);
            var dialog = new SaveFileDialog
            {
                Title = "保存音频预设", FileName = preset == "当前工作区" ? "我的音频预设" : preset,
                AddExtension = true, DefaultExt = ".json", InitialDirectory = SettingsStore.Presets,
                Filter = "AudioDSP 预设 (*.json)|*.json", OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) != true) return;
            SettingsStore.Export(dialog.FileName, settings);
            PresetName.Text = preset = Path.GetFileNameWithoutExtension(dialog.FileName);
            ScheduleSave();
            Notify($"预设已保存 · {dialog.FileName}");
        }
        catch (Exception error) { Notify($"预设保存失败 · {error.Message}", true); }
    }

    private async void LoadPreset(object sender, RoutedEventArgs args)
    {
        if (!ready || busy) return;
        try
        {
            Directory.CreateDirectory(SettingsStore.Presets);
            var dialog = new OpenFileDialog
            {
                Title = "载入音频预设", InitialDirectory = SettingsStore.Presets, CheckFileExists = true,
                Filter = "AudioDSP 预设 (*.json)|*.json"
            };
            if (dialog.ShowDialog(this) != true) return;
            var imported = SettingsStore.Import(dialog.FileName);
            if (running)
            {
                await SwitchEngine();
                if (running || closing) return;
            }
            preset = imported.Name;
            selected = page = 0;
            sweepTraces.Clear();
            Commit(imported.Settings, true);
            Notify("已载入预设。请确认音源、输出设备和音量后开始播放。");
        }
        catch (Exception error) { Notify($"预设读取失败 · {error.Message}", true); }
    }

    private static void OpenTarget(Window owner, string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) { MessageBox.Show(owner, error.Message, "无法打开", MessageBoxButton.OK, MessageBoxImage.Information); }
    }

    private void OpenSettings(object sender, RoutedEventArgs args)
    {
        var dialog = new ToolWindow(this, "运行设置");
        bool startAtLogon = false;
        bool available = true;
        try { startAtLogon = SettingsStore.AutoStart; }
        catch (Exception error)
        {
            available = false;
            dialog.Note($"无法读取登录启动设置 · {error.Message}", "Amber");
        }
        var autorun = dialog.Option("登录 Windows 时启动 AudioDSP 并收至托盘", startAtLogon);
        autorun.IsEnabled = available;
        var resume = dialog.Option("打开应用时自动启动上次的虚拟线或回采配置", autoEngine);
        var minimize = dialog.Option("点击关闭按钮时留在托盘运行", closeToTray);
        dialog.Note("物理录音端需要手动确认。托盘菜单可打开窗口、切换输出、静音和退出。");
        dialog.Note("缓冲与设备同步", "Text");
        dialog.Note("选择任一输出，进入「同步监测」可查看各路状态。停止输出后可调节所有设备的目标缓冲。");
        dialog.Note("快捷键", "Text");
        dialog.Note("Ctrl + Enter   启动或停止       Ctrl + M   全局静音       Ctrl + S   保存预设");
        dialog.Note($"AudioDSP  {typeof(App).Assembly.GetName().Version?.ToString(3)}   ·   Windows x64   ·   设置和诊断日志只保存在本机");
        dialog.ActionButton("设置与日志目录", (_, _) =>
        {
            try { Directory.CreateDirectory(SettingsStore.Root); OpenTarget(dialog, SettingsStore.Root); }
            catch (Exception error) { MessageBox.Show(dialog, error.Message); }
        });
        dialog.ActionButton("取消", (_, _) => dialog.Close());
        dialog.ActionButton("保存", (_, _) =>
        {
            try
            {
                if (available && autorun.IsChecked != startAtLogon) SettingsStore.AutoStart = autorun.IsChecked == true;
                closeToTray = minimize.IsChecked == true;
                autoEngine = resume.IsChecked == true;
                SaveSession();
                dialog.Close();
            }
            catch (Exception error) { MessageBox.Show(dialog, error.Message, "设置未保存"); }
        }, true);
        dialog.ShowDialog();
    }

    private void OpenGuide(object sender, RoutedEventArgs args)
    {
        var guide = new ToolWindow(this, "接线与首次使用", 585);
        guide.Note("方案一   ·   用虚拟声卡控制全部声道", "Accent");
        guide.Note("1.  从 VB-Audio 官网安装 VB-CABLE，按驱动说明重启。先降低音箱音量。\n" +
            "2.  在 Windows 或播放器把播放设备选为 CABLE Input。本窗口点击「用虚拟声卡」或选择「虚拟声卡 · CABLE Output」，关闭系统的“侦听此设备”。\n" +
            "3.  添加输出设备，勾选需要的路，点击「开始输出」。若停止或退出，请把系统播放设备切回物理扬声器。");
        guide.Note("USB 音箱、耳机与外置声卡", "Accent");
        guide.Note("点击「＋ USB 输出」，可一次勾选多台设备。已经启用的设备会打勾。个别驱动没有提供 USB 标识时，也可通过右侧设备列表选择。");
        guide.Note("方案二   ·   直接复制已有设备的声音", "Accent");
        guide.Note("把正在播放的设备选为「回采」音源，选择其他扬声器作为输出。来源设备会照常发声，主音量和静音只影响软件转发的声音。");
        guide.Note("手机麦克风", "Accent");
        guide.Note("点主窗口「手机麦克风」生成二维码。手机扫码并授权后，所有校准窗口共用这台手机。需要实时监听时再将它设为输入音源，建议戴耳机避免啸叫。");
        guide.Note("2.1 分频", "Accent");
        guide.Note("选第一路作为主箱、第二路作为有源低音炮，点击「2.1 联动」。先从 80 Hz 试起，调节较早到达那一路的延迟。图表显示滤波器、增益和软件延迟产生的理想响应。");
        guide.Note("首次连接请使用低音量。只使用带保护的成品设备，避免直接驱动裸高音单元。", "Amber");
        guide.ActionButton("VB-CABLE 官网", (_, _) => OpenTarget(guide, "https://vb-audio.com/Cable/"));
        guide.ActionButton("系统声音设置", (_, _) => OpenTarget(guide, "ms-settings:sound"));
        guide.ActionButton("完成", (_, _) => guide.Close(), true);
        guide.ShowDialog();
    }

    private enum CalibrationAction { CheckMicrophone, PreviewReference, PreviewOther, PreviewBoth, Measure }

    private async Task<bool> PrepareCalibration()
    {
        if (!ready || busy) return false;
        if (ConnectedOutputs().Length == 0)
        {
            Notify("请先连接并添加一个物理输出设备。", true);
            return false;
        }
        if (running)
        {
            if (MessageBox.Show(this, "试听和校准期间需要停止当前输出。结束后请手动重新启动。是否继续？",
                "准备试听与校准", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return false;
            await SwitchEngine();
            if (running || closing) return false;
        }
        if (ConnectedOutputs().Length > 0) return true;
        Notify("没有在线的输出设备，请检查连接。", true);
        return false;
    }

    private async void OpenCalibration(object sender, RoutedEventArgs args)
    {
        if (!await PrepareCalibration()) return;
        var outputs = ConnectedOutputs();
        var dialog = new ToolWindow(this, "测试声音与延迟校准", 620);
        dialog.Note("试听和测量绕过软件音量、通道静音和分频。请先降低设备音量，摘下耳机。", "Amber");
        dialog.Note("试听无需麦克风。测试麦克风时说话 3 秒，测量延迟时保持安静。声音仅在内存中处理。");
        dialog.Note("测量麦克风", "Text");
        var micRow = new DockPanel();
        var checkMic = new Button { Content = "测试麦克风", Margin = new Thickness(8, 0, 0, 0), MinWidth = 98 };
        DockPanel.SetDock(checkMic, Dock.Right);
        micRow.Children.Add(checkMic);
        var mic = new ComboBox { DisplayMemberPath = nameof(DeviceInfo.Name), SelectedValuePath = nameof(DeviceInfo.Id) };
        var connectPhone = new Button { Content = "连接手机", Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(connectPhone, Dock.Right);
        micRow.Children.Add(connectPhone);
        connectPhone.Click += (_, _) => { if (ShowPhone(dialog)) mic.SelectedValue = Routing.PhoneId; };
        micRow.Children.Add(mic);
        dialog.Body.Children.Add(micRow);
        var micInfo = dialog.Note("");
        micInfo.Margin = new Thickness(0, 4, 0, 0);
        micInfo.FontSize = 12;
        string[] names = outputs.Select(route => $"{route.Name}  ·  {route.DeviceName}{(route.Enabled ? "" : "  [已停用]")}").ToArray();
        (ComboBox Device, Button Listen) AddSpeaker(string label, int index)
        {
            bool visible = index < outputs.Length;
            if (visible) dialog.Note(label, "Text");
            var row = new DockPanel();
            var listen = new Button { Content = "试听", Margin = new Thickness(8, 0, 0, 0), MinWidth = 98, ToolTip = $"在{label}播放选定的测试声音" };
            DockPanel.SetDock(listen, Dock.Right);
            row.Children.Add(listen);
            var selector = new ComboBox { ItemsSource = names, SelectedIndex = visible ? index : 0 };
            row.Children.Add(selector);
            if (visible) dialog.Body.Children.Add(row);
            return (selector, listen);
        }
        var (first, listenFirst) = AddSpeaker("参考输出", 0);
        var (second, listenSecond) = AddSpeaker("对比输出", 1);
        var sounds = new Dictionary<TestSound, string>
        {
            [TestSound.Sweep] = "校准扫频",
            [TestSound.Sine] = "正弦纯音",
            [TestSound.PinkNoise] = "粉红噪声",
            [TestSound.WhiteNoise] = "白噪声",
            [TestSound.Beat] = "节拍 · 四拍",
            [TestSound.Melody] = "短旋律",
            [TestSound.LeftRight] = "左右声道 · 先左后右"
        };
        var soundRow = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        foreach (var width in new[] { new GridLength(72), new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            soundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        Put(soundRow, 0, Caption("测试声音"));
        var sound = Put(soundRow, 1, new ComboBox
        {
            ItemsSource = sounds, DisplayMemberPath = "Value", SelectedValuePath = "Key",
            SelectedValue = TestSound.Sweep, ToolTip = "仅用于试听。自动测量固定使用三轮校准扫频。"
        });
        var frequency = Put(soundRow, 2, new ComboBox
        {
            Width = 106, DisplayMemberPath = "Value", SelectedValuePath = "Key", ToolTip = "选择正弦纯音频率"
        });
        var listenBoth = Put(soundRow, 3, new Button
        {
            Content = "依次试听", Width = 98, ToolTip = "先播放参考输出，再播放对比输出",
            Visibility = outputs.Length > 1 ? Visibility.Visible : Visibility.Collapsed
        });
        dialog.Body.Children.Add(soundRow);
        var bass = dialog.Option("低频模式 40～115 Hz，适用于低音炮与主箱", settings.Mode == RoutingMode.Crossover);
        TestSound SelectedSound() => (TestSound)sound.SelectedValue;
        void UpdateSound()
        {
            frequency.Visibility = SelectedSound() == TestSound.Sine ? Visibility.Visible : Visibility.Collapsed;
        }
        void UpdateFrequencies()
        {
            int[] choices = bass.IsChecked == true
                ? [40, 45, 50, 55, 60, 63, 70, 75, 80, 85, 90, 95, 100, 110, 115]
                : [250, 315, 400, 440, 500, 630, 800, 1000, 1250, 1600, 2000, 2500, 3150, 3500];
            frequency.ItemsSource = choices.ToDictionary(hz => hz, hz => $"{hz} Hz");
            frequency.SelectedValue = bass.IsChecked == true ? 80 : 440;
        }
        UpdateFrequencies();
        UpdateSound();
        sound.SelectionChanged += (_, _) => UpdateSound();
        var controls = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        foreach (int width in new[] { 72, 0, 85, 48, 48 })
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        Put(controls, 0, Caption("测试音量"));
        var level = Put(controls, 1, new Slider
        {
            Minimum = DelayCalibration.MinimumLevelDb, Maximum = DelayCalibration.MaximumLevelDb(bass.IsChecked == true),
            Value = DelayCalibration.DefaultLevelDb(bass.IsChecked == true), IsSnapToTickEnabled = true,
            TickFrequency = 3, SmallChange = 3, LargeChange = 3, ToolTip = "每档 3 dB，向右提高音量，仅用于试听和测量"
        });
        var value = Put(controls, 2, EditorReadout(""));
        var down = Put(controls, 3, new Button { Content = "−3", Padding = new Thickness(2), MinHeight = 27 });
        var up = Put(controls, 4, new Button { Content = "+3", Padding = new Thickness(2), MinHeight = 27 });
        dialog.Body.Children.Add(controls);
        var monitor = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var peakLabel = EditorReadout("等待输入");
        peakLabel.MinWidth = 142;
        peakLabel.TextAlignment = TextAlignment.Right;
        DockPanel.SetDock(peakLabel, Dock.Right);
        monitor.Children.Add(peakLabel);
        monitor.Children.Add(Caption("麦克风电平"));
        var meter = new PeakMeter { Height = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0), RangeDb = 105 };
        monitor.Children.Add(meter);
        dialog.Body.Children.Add(monitor);
        var result = dialog.Note("");
        result.MinHeight = 44;
        CancellationTokenSource? cancel = null;
        CalibrationResult? measured = null;
        var sweep = dialog.ActionButton("扫频校准");
        var inputSettings = dialog.ActionButton("输入设置", (_, _) => OpenTarget(dialog, "ms-settings:sound"));
        var system = dialog.ActionButton("设备音量", (_, _) => ShowDeviceVolumes(dialog));
        var cancelButton = dialog.ActionButton("关闭", (_, _) =>
        {
            if (cancel != null) cancel.Cancel();
            else dialog.Close();
        });
        var apply = dialog.ActionButton("应用补偿", (_, _) =>
        {
            if (measured == null) return;
            var next = Routing.Calibrated(settings, outputs[first.SelectedIndex].Id, outputs[second.SelectedIndex].Id, measured.DifferenceMs);
            if (Commit(next, true)) dialog.DialogResult = true;
        });
        apply.IsEnabled = false;
        var start = dialog.ActionButton("开始测量", primary: true);
        sweep.Click += (_, _) =>
        {
            ShowSweepCalibration(dialog, outputs[first.SelectedIndex].Id, mic.SelectedValue as string);
            Invalidate();
        };
        start.Click += async (_, _) => await RunTest(CalibrationAction.Measure);
        checkMic.Click += async (_, _) => await RunTest(CalibrationAction.CheckMicrophone);
        listenBoth.Click += async (_, _) => await RunTest(CalibrationAction.PreviewBoth);
        void UpdateActions()
        {
            bool distinct = first.SelectedIndex != second.SelectedIndex;
            checkMic.IsEnabled = mic.SelectedIndex >= 0 && cancel == null;
            listenBoth.IsEnabled = distinct && cancel == null;
            start.IsEnabled = checkMic.IsEnabled && distinct;
        }
        void ShowInput()
        {
            var selectedMic = mic.SelectedItem as DeviceInfo;
            UpdateActions();
            if (selectedMic == null)
            {
                micInfo.Text = "请选择电脑麦克风，或点「连接手机」扫码添加。";
                return;
            }
            if (selectedMic.Id == Routing.PhoneId)
            {
                micInfo.Text = $"手机麦克风   ·   {selectedMic.SampleRate} Hz   ·   请把手机固定在听音位，保持浏览器在前台。";
                return;
            }
            string hint = selectedMic.Name.Contains("EDIFIER R20", StringComparison.OrdinalIgnoreCase)
                ? "请确认领夹麦已插入主箱侧面的 3.5 mm 接口。"
                : "检查麦克风连接和硬件静音开关。";
            try
            {
                var state = DeviceVolume.ReadMicrophone(selectedMic.Id);
                string volume = state == null ? "音量未知" : $"{state.Percent}%{(state.Muted ? " · 已静音" : "")}";
                micInfo.Text = $"Windows 输入 {volume}   ·   {hint}";
            }
            catch (Exception) { micInfo.Text = "暂时无法读取输入设备，请检查连接或重新选择。"; }
        }
        void RefreshInputs()
        {
            if (cancel != null) return;
            var inputs = Available.Where(device => device.IsInput && !Routing.IsCable(device)).ToArray();
            if (mic.ItemsSource != null && inputs.SequenceEqual(mic.Items.Cast<DeviceInfo>())) return;
            var id = mic.SelectedValue as string ?? Routing.PhoneId;
            mic.ItemsSource = inputs;
            mic.SelectedIndex = Array.FindIndex(inputs, item => item.Id == id);
            ShowInput();
        }
        void UpdateLevel()
        {
            value.Text = $"{level.Value:0} dBFS";
            value.Foreground = BrushFor(level.Value > DelayCalibration.DefaultLevelDb(bass.IsChecked == true) + 6 ? "Amber" : "Accent");
            up.IsEnabled = level.Value < level.Maximum;
            down.IsEnabled = level.Value > level.Minimum;
        }
        void Invalidate()
        {
            measured = null;
            apply.IsEnabled = false;
            meter.Reset();
            peakLabel.Text = "等待输入";
            peakLabel.Foreground = BrushFor("Dim");
            UpdateActions();
            result.Foreground = BrushFor("Dim");
            result.Text = outputs.Length == 1 ? "当前可以单路试听。添加第二台设备后可比较声音、测量延迟。" :
                first.SelectedIndex == second.SelectedIndex ? "请为参考和对比输出选择不同设备。" :
                $"测试声音仅用于试听。自动测量使用三轮{(bass.IsChecked == true ? "低频扫频（40～115 Hz）" : "扫频（250～3500 Hz）")}。";
        }
        UpdateLevel();
        RefreshInputs();
        Invalidate();
        mic.SelectionChanged += (_, _) => { Invalidate(); ShowInput(); };
        first.SelectionChanged += (_, _) => Invalidate();
        second.SelectionChanged += (_, _) => Invalidate();
        bass.Click += (_, _) =>
        {
            UpdateFrequencies();
            level.Maximum = DelayCalibration.MaximumLevelDb(bass.IsChecked == true);
            level.Value = DelayCalibration.DefaultLevelDb(bass.IsChecked == true);
            Invalidate();
            UpdateLevel();
        };
        level.ValueChanged += (_, _) => { UpdateLevel(); Invalidate(); };
        down.Click += (_, _) => level.Value -= 3;
        up.Click += (_, _) => level.Value += 3;
        listenFirst.Click += async (_, _) => await RunTest(CalibrationAction.PreviewReference);
        listenSecond.Click += async (_, _) => await RunTest(CalibrationAction.PreviewOther);

        async Task RunTest(CalibrationAction action)
        {
            if (cancel != null) return;
            bool checkOnly = action == CalibrationAction.CheckMicrophone;
            bool preview = action is CalibrationAction.PreviewReference or CalibrationAction.PreviewOther or CalibrationAction.PreviewBoth;
            var chosenMic = mic.SelectedItem as DeviceInfo;
            bool needsPair = action is CalibrationAction.Measure or CalibrationAction.PreviewBoth;
            if ((!preview && chosenMic == null) || (needsPair && first.SelectedIndex == second.SelectedIndex))
            {
                result.Text = "请指定麦克风和两台不同的输出设备。";
                return;
            }
            Invalidate();
            cancel = new CancellationTokenSource();
            var context = cancel;
            connectPhone.IsEnabled = false;
            sweep.IsEnabled = soundRow.IsEnabled = mic.IsEnabled = checkMic.IsEnabled = inputSettings.IsEnabled = first.IsEnabled = second.IsEnabled = bass.IsEnabled = start.IsEnabled = controls.IsEnabled =
                system.IsEnabled = listenFirst.IsEnabled = listenSecond.IsEnabled = false;
            cancelButton.Content = preview ? "停止试听" : checkOnly ? "停止测试" : "取消测量";
            var progress = new Progress<string>(text => { if (context == cancel) result.Text = text; });
            float highest = 0;
            void ShowPeak(float peak)
            {
                meter.SetPeak(peak);
                highest = Math.Max(peak, highest);
                peakLabel.Text = highest < 0.000001 ? "无信号" : $"总峰值 {20 * Math.Log10(highest):F1} dBFS";
                peakLabel.Foreground = BrushFor(highest is > 0.85f or < 0.0001f ? "Amber" : "Accent");
            }
            var peaks = new Progress<float>(peak => { if (context == cancel) ShowPeak(peak); });
            bool remote = !preview && chosenMic?.Id == Routing.PhoneId;
            void TrackPeak(float? value)
            {
                if (value.HasValue && context == cancel) ShowPeak(value.Value);
            }
            if (remote) phone.Changed += TrackPeak;
            try
            {
                if (checkOnly)
                {
                    result.Text = "正在测试麦克风，请对着麦克风正常说话 3 秒。";
                    var test = remote
                        ? await DelayCalibration.CheckMicrophoneAsync(RequirePhone(), peaks, context.Token)
                        : await DelayCalibration.CheckMicrophoneAsync(chosenMic!.Id, peaks, context.Token);
                    ShowPeak(test.Peak);
                    result.Foreground = BrushFor(test.Detected ? "Accent" : "Amber");
                    result.Text = test.Message;
                    return;
                }
                var reference = outputs[first.SelectedIndex];
                var other = outputs[second.SelectedIndex];
                if (preview)
                {
                    var kind = SelectedSound();
                    int? hz = kind == TestSound.Sine ? (int)frequency.SelectedValue : null;
                    string description = sounds[kind] + (hz.HasValue ? $" {hz} Hz" : "");
                    async Task Play(OutputSettings target, bool alternate)
                    {
                        result.Text = $"正在试听「{target.Name}」 · {description} · {value.Text}";
                        await DelayCalibration.PreviewAsync(target.DeviceId, alternate, bass.IsChecked == true,
                            (int)level.Value, context.Token, kind, hz);
                    }
                    if (action != CalibrationAction.PreviewOther) await Play(reference, false);
                    if (action == CalibrationAction.PreviewBoth) await Task.Delay(350, context.Token);
                    if (action != CalibrationAction.PreviewReference) await Play(other, true);
                    result.Text = $"{description}试听结束。自动测量使用校准扫频。";
                    return;
                }
                peakLabel.Text = "等待信号";
                measured = remote
                    ? await DelayCalibration.MeasureAsync(RequirePhone(), reference.DeviceId, other.DeviceId,
                        progress, context.Token, bass.IsChecked == true, (int)level.Value, peaks)
                    : await DelayCalibration.MeasureAsync(chosenMic!.Id, reference.DeviceId, other.DeviceId,
                        progress, context.Token, bass.IsChecked == true, (int)level.Value, peaks);
                var delta = measured.DifferenceMs;
                result.Foreground = BrushFor("Accent");
                result.Text = $"{measured.Message}\n确认后将替换两路原延迟。{reference.Name}  {Math.Max(0, delta):0.00} ms，" +
                              $"{other.Name}  {Math.Max(0, -delta):0.00} ms，可信度 {measured.Confidence:P0}。";
                apply.IsEnabled = Math.Abs(delta) <= 2000;
            }
            catch (OperationCanceledException) { result.Text = "已取消，原设置保持不变。"; }
            catch (Exception error)
            {
                result.Foreground = BrushFor("Amber");
                string reason = error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005)
                    ? "设备访问被拒绝，请检查 Windows 麦克风隐私设置和设备权限。" : error.Message;
                result.Text = $"{(preview ? "试听失败" : checkOnly ? "麦克风测试失败" : "测量未通过")} · {reason}";
            }
            finally
            {
                phone.Changed -= TrackPeak;
                connectPhone.IsEnabled = true;
                context.Dispose();
                cancel = null;
                meter.Reset();
                if (highest > 0) meter.SetPeak(highest);
                sweep.IsEnabled = soundRow.IsEnabled = mic.IsEnabled = inputSettings.IsEnabled = first.IsEnabled = second.IsEnabled = bass.IsEnabled = controls.IsEnabled =
                    system.IsEnabled = listenFirst.IsEnabled = listenSecond.IsEnabled = true;
                RefreshInputs();
                ShowInput();
                cancelButton.Content = "关闭";
            }
        }
        dialog.Closing += (_, close) =>
        {
            if (cancel == null) return;
            close.Cancel = true;
            cancel.Cancel();
        };
        DevicesChanged += RefreshInputs;
        dialog.Activated += (_, _) => ShowInput();
        try
        {
            if (dialog.ShowDialog() == true) Notify("两路延迟已更新。请重新开始输出，并在听音位验证效果。");
        }
        finally { DevicesChanged -= RefreshInputs; }
    }
}
