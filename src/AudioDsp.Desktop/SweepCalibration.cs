using AudioDsp.Audio;
using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private async void OpenSweepCalibration(object sender, RoutedEventArgs args)
    {
        if (await PrepareCalibration()) ShowSweepCalibration(this, Current.Id, null);
    }

    private enum SweepAction { Preview, Microphone, Measure }

    private void ShowSweepCalibration(Window owner, string routeId, string? micId)
    {
        var dialog = new ToolWindow(owner, "扫频校准", TuningWidth);
        dialog.Note("先摘下耳机、调低设备音量，暂停音乐并固定麦克风。扫频保留分频与均衡，绕过静音、增益和延迟。", "Amber");
        var controls = new UniformGrid { Columns = dialog.Width >= 1020 ? 2 : 1 };
        dialog.Body.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"), Padding = new Thickness(12, 1, 12, 9),
            Margin = new Thickness(0, 5, 0, 0), Child = controls
        });
        Grid Row(string title, params int[] widths)
        {
            bool left = controls.Columns == 2 && controls.Children.Count % 2 == 0;
            var row = new Grid { Margin = new Thickness(0, 8, left ? 20 : 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(81) });
            foreach (int width in widths)
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
            Put(row, 0, Caption(title));
            controls.Children.Add(row);
            return row;
        }
        var speakerRow = Row("测量输出", 0, 100);
        var speaker = Put(speakerRow, 1, new ComboBox { SelectedValuePath = nameof(Choice.Id) });
        var preview = Put(speakerRow, 2, new Button { Content = "试听扫频", ToolTip = "只播放所选输出，不打开麦克风" });
        var micRow = Row("测量麦克风", 0, 94, 100);
        var mic = Put(micRow, 1, new ComboBox { DisplayMemberPath = nameof(DeviceInfo.Name), SelectedValuePath = nameof(DeviceInfo.Id) });
        var connectPhone = Put(micRow, 2, new Button { Content = "连接手机" });
        connectPhone.Click += (_, _) => { if (ShowPhone(dialog)) mic.SelectedValue = Routing.PhoneId; };
        var check = Put(micRow, 3, new Button { Content = "测试麦克风" });
        var rangeRow = Row("扫频范围", 0, 74, 32, 74, 32);
        var preset = Put(rangeRow, 1, new ComboBox
        {
            ItemsSource = new[] { "按当前分频", "主音箱  ·  80～16000 Hz", "低音炮  ·  25～200 Hz", "全频  ·  20～20000 Hz", "自定义" },
            SelectedIndex = 0
        });
        var low = Put(rangeRow, 2, new TextBox
        {
            MaxLength = 5, FontFamily = EditorDigits, FontSize = 14, HorizontalContentAlignment = HorizontalAlignment.Right,
            ToolTip = "起始频率，最低 20 Hz"
        });
        Put(rangeRow, 3, Caption("至"));
        var high = Put(rangeRow, 4, new TextBox
        {
            MaxLength = 5, FontFamily = EditorDigits, FontSize = 14, HorizontalContentAlignment = HorizontalAlignment.Right,
            ToolTip = "终止频率，最高 20000 Hz"
        });
        Put(rangeRow, 5, EditorReadout("Hz"));
        var channelRow = Row("测试声道", 0, 100);
        var channel = Put(channelRow, 1, new ComboBox
        {
            ItemsSource = new[] { "左右同时", "左声道", "右声道" },
            SelectedIndex = 0,
            ToolTip = "可分别测量左、右声道。单声道输出设备无法产生真正的左右分离。"
        });
        var volumeRow = Row("扫频音量", 0, 88, 100);
        var level = Put(volumeRow, 1, new Slider
        {
            Minimum = -54, Maximum = -18, Value = -36, TickFrequency = 3, IsSnapToTickEnabled = true,
            SmallChange = 3, LargeChange = 3
        });
        var levelText = Put(volumeRow, 2, EditorReadout("−36 dBFS"));
        levelText.TextAlignment = TextAlignment.Center;
        levelText.Foreground = BrushFor("Accent");
        var volume = Put(volumeRow, 3, new Button { Content = "设备音量" });
        volume.Click += (_, _) => ShowDeviceVolumes(dialog);
        var meterRow = Row("麦克风电平", 0, 145);
        var meter = Put(meterRow, 1, new PeakMeter { Height = 9, RangeDb = 105 });
        var peak = Put(meterRow, 2, EditorReadout("等待输入"));
        peak.TextAlignment = TextAlignment.Right;
        var ambient = Put(Row("环境底噪", 0), 1, new CheckBox
        {
            Content = "测量前先采集 3 秒，按频段扣除底噪", IsChecked = true
        });
        var editor = new GraphicEqualizer();
        dialog.Body.Children.Add(editor);
        var status = dialog.Note("");
        status.MinHeight = 21;
        var suggestions = dialog.Note("", "Accent");
        suggestions.FontFamily = EditorDigits;
        suggestions.Margin = new Thickness(0, 1, 0, 0);
        suggestions.Visibility = Visibility.Collapsed;
        var undo = dialog.ActionButton("还原 EQ");
        undo.ToolTip = "恢复打开此窗口时的 60 段调音和参数均衡";
        var close = dialog.ActionButton("关闭");
        var apply = dialog.ActionButton("应用建议");
        var measure = dialog.ActionButton("测量频响", primary: true);
        var original = new Dictionary<string, OutputSettings>();
        SweepResult? result = null;
        SweepTrace? trace = null;
        CancellationTokenSource? cancellation = null;
        bool updating = false;
        OutputSettings? Route() => settings.Outputs.FirstOrDefault(item => item.Id == speaker.SelectedValue as string);
        SweepChannel SelectedChannel() => channel.SelectedIndex switch
        {
            1 => SweepChannel.Left,
            2 => SweepChannel.Right,
            _ => SweepChannel.Stereo
        };
        string ChannelName() => channel.SelectedIndex switch
        {
            1 => "左声道",
            2 => "右声道",
            _ => "左右同时"
        };
        bool ParseRange(out int lower, out int upper)
        {
            int.TryParse(low.Text, out lower);
            int.TryParse(high.Text, out upper);
            return lower is >= 20 and <= 10000 && upper <= 20000 && upper >= lower * 2;
        }

        void UpdateButtons()
        {
            bool idle = cancellation == null;
            var route = Route();
            controls.IsEnabled = idle;
            editor.IsEnabled = idle && route != null;
            preview.IsEnabled = idle && route != null && ParseRange(out _, out _);
            check.IsEnabled = idle && mic.SelectedIndex >= 0;
            measure.IsEnabled = preview.IsEnabled && check.IsEnabled;
            apply.IsEnabled = idle && route != null && result?.Corrections.Length > 0;
            undo.IsEnabled = idle && route != null && original.ContainsKey(route.Id);
            close.Content = idle ? "关闭" : "停止";
        }

        void ResetResult()
        {
            if (updating) return;
            result = null;
            trace = null;
            suggestions.Visibility = Visibility.Collapsed;
            meter.Reset();
            peak.Text = "等待输入";
            bool valid = ParseRange(out _, out _);
            var route = Route();
            editor.Refresh(route, null);
            string? error = route == null ? "请连接并选择一个输出设备。" :
                !valid ? "请输入 20～20000 Hz 范围内的整数，终点至少为起点的两倍。" : null;
            status.Foreground = BrushFor(error == null ? "Dim" : "Amber");
            status.Text = error ?? (mic.SelectedIndex < 0 ? "可直接调音。选择麦克风后，点击「测量频响」查看各频段 dB。" :
                "测量约 5.5 秒，建议只削峰。60 段调音直接保存至当前输出。");
            UpdateButtons();
        }

        void SetRange()
        {
            if (updating) return;
            var route = Route();
            int start = route?.LowPass is { Enabled: true, Frequency: <= 400 } ? 25 : 80;
            int end = 16000;
            if (route?.HighPass is { Enabled: true } hp) start = (int)Math.Ceiling(hp.Frequency);
            if (route?.LowPass is { Enabled: true } lp) end = (int)Math.Floor(lp.Frequency);
            if (Available.FirstOrDefault(device => device.Id == route?.DeviceId) is { SampleRate: > 0 } speakerDevice)
                end = Math.Min(end, DelayCalibration.SweepLimitHz(speakerDevice.SampleRate));
            if (mic.SelectedItem is DeviceInfo { SampleRate: > 0 } microphone)
                end = Math.Min(end, DelayCalibration.SweepLimitHz(microphone.SampleRate));
            if (route?.HighPass.Enabled != true) start = Math.Min(start, Math.Max(20, end / 2));
            (int lower, int upper) = preset.SelectedIndex switch
            {
                1 => (80, 16000),
                2 => (25, 200),
                3 => (20, 20000),
                _ => (start, end)
            };
            if (preset.SelectedIndex != 4)
            {
                updating = true;
                low.Text = lower.ToString();
                high.Text = upper.ToString();
                updating = false;
            }
            ResetResult();
        }

        void EditRange(object sender, TextChangedEventArgs args)
        {
            if (updating) return;
            if (preset.SelectedIndex == 4) ResetResult();
            else preset.SelectedIndex = 4;
        }

        void RefreshDevicesList()
        {
            if (cancellation != null) return;
            var targets = ConnectedOutputs().Select(route => new Choice(route.Id, route.DeviceName,
                $"{route.Name}  ·  {route.DeviceName}{(route.Enabled ? "" : "  [已停用]")}")).ToArray();
            var inputs = Available.Where(device => device.IsInput && !Routing.IsCable(device)).ToArray();
            if (speaker.ItemsSource != null && targets.SequenceEqual(speaker.Items.Cast<Choice>()) &&
                inputs.SequenceEqual(mic.Items.Cast<DeviceInfo>())) return;
            bool initial = speaker.ItemsSource == null;
            string? targetId = initial ? routeId : speaker.SelectedValue as string;
            string? selectedMic = (initial ? micId : mic.SelectedValue as string) ?? Routing.PhoneId;
            updating = true;
            speaker.ItemsSource = targets;
            speaker.SelectedIndex = Array.FindIndex(targets, target => target.Id == targetId);
            if (initial && speaker.SelectedIndex < 0 && targets.Length > 0) speaker.SelectedIndex = 0;
            mic.ItemsSource = inputs;
            mic.SelectedIndex = Array.FindIndex(inputs, input => input.Id == selectedMic);
            updating = false;
            SetRange();
        }

        RefreshDevicesList();
        speaker.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            level.Value = -36;
            preset.SelectedIndex = 0;
            SetRange();
        };
        mic.SelectionChanged += (_, _) => SetRange();
        channel.SelectionChanged += (_, _) => ResetResult();
        ambient.Click += (_, _) => ResetResult();
        preset.SelectionChanged += (_, _) => SetRange();
        low.TextChanged += EditRange;
        high.TextChanged += EditRange;
        level.ValueChanged += (_, _) =>
        {
            levelText.Text = $"{level.Value:0} dBFS";
            levelText.Foreground = BrushFor(level.Value > -30 ? "Amber" : "Accent");
            ResetResult();
        };
        preview.Click += async (_, _) => await RunSweep(SweepAction.Preview);
        check.Click += async (_, _) => await RunSweep(SweepAction.Microphone);
        measure.Click += async (_, _) => await RunSweep(SweepAction.Measure);
        editor.Edited += values =>
        {
            var route = Route();
            if (route == null || cancellation != null || !SetGraphicEq(route, values)) return;
            original.TryAdd(route.Id, route);
            result = null;
            suggestions.Visibility = Visibility.Collapsed;
            editor.Refresh(Route(), trace);
            status.Foreground = BrushFor("Accent");
            status.Text = $"已更新「{route.Name}」的 60 段调音。重新测量可验证效果并刷新建议。";
            UpdateButtons();
        };
        apply.Click += (_, _) => ChangeEq(false);
        undo.Click += (_, _) => ChangeEq(true);
        close.Click += (_, _) =>
        {
            if (cancellation == null) dialog.Close();
            else cancellation.Cancel();
        };
        dialog.Closing += (_, closeArgs) =>
        {
            if (cancellation == null) return;
            closeArgs.Cancel = true;
            cancellation.Cancel();
        };
        DevicesChanged += RefreshDevicesList;
        try { dialog.ShowDialog(); }
        finally { DevicesChanged -= RefreshDevicesList; }

        void ChangeEq(bool restore)
        {
            var route = Route();
            if (route == null || cancellation != null) return;
            OutputSettings nextRoute;
            if (restore)
            {
                if (!original.TryGetValue(route.Id, out var saved)) return;
                nextRoute = route with { Eq = saved.Eq, GraphicEqDb = saved.GraphicEqDb };
            }
            else
            {
                if (result == null || result.Corrections.Length == 0) return;
                int next = 0;
                var bands = route.Eq.Select(band => !band.Enabled && next < result.Corrections.Length
                    ? result.Corrections[next++] : band).ToArray();
                if (next != result.Corrections.Length) return;
                nextRoute = route with { Eq = bands };
            }
            var routes = settings.Outputs.ToArray();
            int slot = Array.FindIndex(routes, item => item.Id == route.Id);
            routes[slot] = nextRoute;
            if (!Commit(settings with { Outputs = routes }, true)) return;
            if (restore) original.Remove(route.Id);
            else original.TryAdd(route.Id, route);
            page = 1;
            SelectRoute(slot);
            result = null;
            suggestions.Visibility = Visibility.Collapsed;
            editor.Refresh(nextRoute, trace);
            status.Foreground = BrushFor("Accent");
            status.Text = restore ? $"已还原「{route.Name}」进入校准前的均衡设置。" :
                $"已应用到「{route.Name}」的空闲 EQ 段。可重新测量验证，关闭窗口前可点「还原 EQ」。";
            UpdateButtons();
        }

        async Task RunSweep(SweepAction action)
        {
            if (cancellation != null) return;
            var target = Route();
            var microphone = mic.SelectedValue as string;
            if (action != SweepAction.Preview && microphone == null) return;
            bool valid = ParseRange(out int lower, out int upper);
            if (action != SweepAction.Microphone && (target == null || !valid)) return;
            ResetResult();
            using var context = new CancellationTokenSource();
            cancellation = context;
            UpdateButtons();
            int db = (int)level.Value;
            float highest = 0;
            var progress = new Progress<string>(text => { if (context == cancellation) status.Text = text; });
            void ShowPeak(float? current)
            {
                if (context != cancellation || current is not float value) return;
                meter.SetPeak(value);
                highest = Math.Max(highest, value);
                peak.Text = highest < 0.000001 ? "无信号" : $"峰值 {20 * Math.Log10(highest):F1} dBFS";
            }
            var peaks = new Progress<float>(value => ShowPeak(value));
            bool remote = microphone == Routing.PhoneId && action != SweepAction.Preview;
            if (remote) phone.Changed += ShowPeak;
            try
            {
                if (action == SweepAction.Microphone)
                {
                    status.Text = "请对着麦克风正常说话 3 秒。";
                    var test = remote
                        ? await DelayCalibration.CheckMicrophoneAsync(RequirePhone(), peaks, context.Token)
                        : await DelayCalibration.CheckMicrophoneAsync(microphone!, peaks, context.Token);
                    status.Foreground = BrushFor(test.Detected ? "Accent" : "Amber");
                    status.Text = test.Detected ? "检测到持续输入。请固定麦克风，保持安静后点「测量频响」。" : test.Message;
                }
                else if (action == SweepAction.Preview)
                {
                    status.Text = $"正在试听「{target!.Name}」  ·  {ChannelName()}  ·  {lower}～{upper} Hz  ·  {db} dBFS";
                    await DelayCalibration.PreviewSweepAsync(target, lower, upper, db, context.Token, SelectedChannel());
                    status.Text = "扫频试听结束，未采集麦克风。";
                }
                else
                {
                    status.Text = $"正在测量{ChannelName()}，请保持安静。";
                    result = remote
                        ? await DelayCalibration.MeasureSweepAsync(RequirePhone(), target!, lower, upper,
                            db, progress, peaks, context.Token, ambient.IsChecked == true, SelectedChannel())
                        : await DelayCalibration.MeasureSweepAsync(microphone!, target!, lower, upper,
                            db, progress, peaks, context.Token, ambient.IsChecked == true, SelectedChannel());
                    RememberSweep(target!, result);
                    trace = LastSweep(target, SelectedChannel());
                    editor.Refresh(target, trace, result.Corrections.Length > 0);
                    int count = result.Points.Count(point => double.IsFinite(point.MeasuredDb));
                    string summary = result.Corrections.Length > 0 ? $"建议使用 {result.Corrections.Length} 个空闲段削峰，确认后应用。" :
                        target!.Eq.All(band => band.Enabled) ? "均衡段已用满，保留现有设置。" : "没有需要削弱的可靠峰值。";
                    string noise = result.AmbientDb is double floor ? $"底噪 {floor:F1} dBFS  ·  " : "";
                    status.Text = $"{ChannelName()}  ·  {noise}估计信噪比 {result.SignalToNoiseDb:F1} dB  ·  有效频点 {count}/{result.Points.Length}  ·  {summary}";
                    suggestions.Text = string.Join("     ", result.Corrections.Select(band =>
                        $"{band.Frequency:0} Hz  {band.GainDb:F1} dB  Q {band.Q:0.##}"));
                    if (result.Corrections.Length > 0) suggestions.Visibility = Visibility.Visible;
                }
            }
            catch (OperationCanceledException) { status.Text = "已停止，本次未更改设置。"; }
            catch (Exception error)
            {
                status.Foreground = BrushFor("Amber");
                status.Text = error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005)
                    ? "设备访问被拒绝，请检查 Windows 麦克风权限。" : error.Message;
            }
            finally
            {
                phone.Changed -= ShowPeak;
                cancellation = null;
                meter.Reset();
                if (highest > 0) meter.SetPeak(highest);
                RefreshDevicesList();
                UpdateButtons();
            }
        }
    }
}
