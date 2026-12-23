using AudioDsp.Audio;
using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private async void OpenAutomaticCalibration(object sender, RoutedEventArgs args)
    {
        if (!await PrepareCalibration()) return;
        var dialog = new ToolWindow(this, "一键校准  ·  音量、延迟和 EQ", 794);
        dialog.Note("请摘下耳机、调低设备音量，暂停音乐并将麦克风固定在听音位。测延迟会绕过软件分频、增益和静音，请勿勾选无硬件保护的独立高音单元。", "Amber");
        Grid Row(Panel parent, params int[] widths)
        {
            var row = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            foreach (int width in widths)
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
            parent.Children.Add(row);
            return row;
        }

        StackPanel Card()
        {
            var content = new StackPanel();
            dialog.Body.Children.Add(new Border
            {
                Style = (Style)FindResource("Card"), Padding = new Thickness(14, 3, 14, 13),
                Margin = new Thickness(0, 10, 0, 0), Child = content
            });
            return content;
        }

        var input = Card();
        var sourceRow = Row(input, 90, 0, 110);
        Put(sourceRow, 0, Caption("测量麦克风"));
        var microphone = Put(sourceRow, 1, new ComboBox { SelectedValuePath = nameof(Choice.Id) });
        var volumes = Put(sourceRow, 2, new Button { Content = "设备音量" });
        phone.Margin = new Thickness(90, 9, 0, 0);
        input.Children.Add(phone);
        var meterRow = Row(input, 90, 0, 114);
        Put(meterRow, 0, Caption("麦克风电平"));
        var meter = Put(meterRow, 1, new PeakMeter { Height = 9, RangeDb = 105 });
        var reading = Put(meterRow, 2, EditorReadout("等待输入"));
        reading.TextAlignment = TextAlignment.Right;
        var levelRow = Row(input, 90, 0, 114);
        Put(levelRow, 0, Caption("探测音量"));
        var level = Put(levelRow, 1, new Slider
        {
            Minimum = -54, Maximum = -18, Value = -36, TickFrequency = 3,
            SmallChange = 3, LargeChange = 3, IsSnapToTickEnabled = true
        });
        var db = Put(levelRow, 2, EditorReadout("−36 dBFS"));
        db.TextAlignment = TextAlignment.Right;
        db.Foreground = BrushFor("Accent");
        var ambientRow = Row(input, 0, 200);
        var ambient = Put(ambientRow, 0, new CheckBox
        {
            Content = "先采集 3 秒环境底噪，按频段扣除", IsChecked = true,
            ToolTip = "用于音量和 EQ。延迟按原始录音测量。"
        });
        var floor = Put(ambientRow, 1, EditorReadout(""));
        floor.TextAlignment = TextAlignment.Right;
        floor.Foreground = BrushFor("Accent");

        var outputPanel = Card();
        int[] columns = [0, 110, 145, 88, 65];
        var header = Row(outputPanel, columns);
        var all = Put(header, 0, new CheckBox { Content = "全部在线输出" });
        Put(header, 1, Caption("设备音量变化")).TextAlignment = TextAlignment.Right;
        Put(header, 2, Caption("延迟变化 / ms")).TextAlignment = TextAlignment.Right;
        Put(header, 3, Caption("信噪比")).TextAlignment = TextAlignment.Right;
        Put(header, 4, Caption("新增 EQ")).TextAlignment = TextAlignment.Right;
        outputPanel.Children.Add(new Border { Height = 1, Background = BrushFor("Line"), Margin = new Thickness(0, 9, 0, 0) });
        var list = new StackPanel();
        outputPanel.Children.Add(list);
        var rows = new List<(CheckBox Check, string Id, TextBlock Volume, TextBlock Delay, TextBlock Snr, TextBlock Eq)>();
        var auto = dialog.Option("全部测量通过后自动应用，降低较响设备的 Windows 音量，替换延迟，只用空闲 EQ 段削峰", true);
        dialog.Note("设备音量会影响其他应用。各路按通带中位电平近似匹配，低音炮与主箱请再试听。取消自动应用可先预览。");
        var progress = new ProgressBar
        {
            Height = 4, Margin = new Thickness(0, 10, 0, 0), BorderThickness = new Thickness(0),
            Background = BrushFor("Raised"), Foreground = BrushFor("Accent")
        };
        dialog.Body.Children.Add(progress);
        var status = dialog.Note("");
        status.MinHeight = 42;
        var undo = dialog.ActionButton("还原上次校准");
        var close = dialog.ActionButton("关闭");
        var apply = dialog.ActionButton("应用结果");
        var start = dialog.ActionButton("一键校准并应用", primary: true);
        CalibrationPlan? pending = null;
        CalibrationPlan? applied = null;
        CancellationTokenSource? measuring = null;
        bool rebuilding = false;
        bool lostDevice = false;
        bool phoneMode = true;
        bool closed = false;
        OutputSettings Route(string id) => settings.Outputs.First(route => route.Id == id);
        OutputSettings[] Selected() => rows.Where(row => row.Check.IsChecked == true).Select(row => Route(row.Id)).ToArray();

        void Feedback(string text, string color = "Dim")
        {
            status.Foreground = BrushFor(color);
            status.Text = text;
        }

        void UpdateButtons()
        {
            bool idle = measuring == null;
            var selectedCount = rows.Count(row => row.Check.IsChecked == true);
            all.IsChecked = selectedCount > 0 && selectedCount == rows.Count;
            all.Content = $"全部在线输出  ·  {selectedCount}/{rows.Count}";
            input.IsEnabled = outputPanel.IsEnabled = auto.IsEnabled = idle;
            microphone.IsEnabled = !phone.Switching;
            undo.IsEnabled = idle && applied != null;
            apply.IsEnabled = idle && pending != null;
            start.Content = auto.IsChecked == true ? "一键校准并应用" : "测量并预览";
            start.IsEnabled = idle && selectedCount > 0 && !phone.Switching &&
                (phoneMode ? phone.Connected != null : microphone.SelectedIndex > 0);
            close.Content = idle ? "关闭" : "停止测量";
        }

        void Reset()
        {
            if (rebuilding || measuring != null) return;
            pending = null;
            progress.Value = 0;
            floor.Text = "";
            foreach (var row in rows)
            {
                row.Volume.Text = row.Snr.Text = row.Eq.Text = "—";
                row.Eq.ToolTip = row.Volume.ToolTip = null;
                row.Delay.Text = $"{Route(row.Id).DelayMs:0.00}";
            }
            var targets = Selected();
            Feedback(targets.Length switch
            {
                0 => "请勾选要校准的物理音箱。已停用和静音的通道也会播放探测声，请仔细确认。",
                1 => "单路只校准 EQ。匹配音量和相对延迟至少需要两台音箱。",
                _ => $"将依次扫频 {targets.Length} 路，再测 {targets.Length - 1} 组相对延迟。全部通过后才可应用，关闭窗口前可以还原。"
            });
            UpdateButtons();
        }

        void RebuildDevices()
        {
            if (closed) return;
            var outputs = ConnectedOutputs();
            var choices = Available.Where(device => device.IsInput && device.Id != Routing.PhoneId && !Routing.IsCable(device))
                .Select(device => new Choice(device.Id, device.Name, $"电脑  ·  {device.Name}"))
                .Prepend(new Choice(Routing.PhoneId, "手机麦克风", phone.Connected == null ? "手机麦克风  ·  扫码连接" : "手机麦克风  ·  已连接")).ToArray();
            if (measuring != null)
            {
                if (Selected().Any(target => !outputs.Any(item => item.Id == target.Id)) ||
                    !choices.Any(item => item.Id == microphone.SelectedValue as string))
                {
                    lostDevice = true;
                    measuring.Cancel();
                }
                return;
            }
            if (microphone.ItemsSource != null && choices.SequenceEqual(microphone.Items.Cast<Choice>()) &&
                rows.Select(row => row.Id).SequenceEqual(outputs.Select(route => route.Id))) return;
            rebuilding = true;
            string previous = microphone.SelectedValue as string ?? Routing.PhoneId;
            microphone.ItemsSource = choices;
            microphone.SelectedValue = choices.Any(choice => choice.Id == previous) ? previous : Routing.PhoneId;
            phoneMode = microphone.SelectedIndex == 0;
            phone.Visibility = phoneMode ? Visibility.Visible : Visibility.Collapsed;
            var checks = rows.ToDictionary(row => row.Id, row => row.Check.IsChecked == true);
            rows.Clear();
            list.Children.Clear();
            foreach (var route in outputs)
            {
                var row = Row(list, columns);
                string suffix = !route.Enabled ? "  [停用]" : route.Muted ? "  [静音]" : "";
                var label = new TextBlock
                {
                    Text = $"{route.Name}{suffix}  ·  {route.DeviceName}",
                    Foreground = ResponsePlot.ColorFor(Array.FindIndex(settings.Outputs, item => item.Id == route.Id)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var check = Put(row, 0, new CheckBox
                {
                    Content = label, ToolTip = label.Text, Tag = route.Id,
                    IsChecked = checks.GetValueOrDefault(route.Id, route.Enabled && !route.Muted &&
                        (!outputs.Any(item => item.Enabled && item.Solo) || route.Solo))
                });
                check.Click += (_, _) => Reset();
                TextBlock Reading(int column)
                {
                    var value = Put(row, column, EditorReadout(""));
                    value.TextAlignment = TextAlignment.Right;
                    value.Foreground = BrushFor("Text");
                    return value;
                }
                rows.Add((check, route.Id, Reading(1), Reading(2), Reading(3), Reading(4)));
            }
            rebuilding = false;
            Reset();
        }

        void SetPeak(float? value)
        {
            if (value == null) meter.Reset();
            else meter.SetPeak(value.Value);
            reading.Text = value == null ? "等待输入" : value < 0.000001f ? "无信号" : $"{20 * Math.Log10(value.Value):F1} dBFS";
            reading.Foreground = BrushFor(value is >= 0.9f or < 0.0001f ? "Amber" : "Dim");
        }

        void Display(CalibrationPlan plan)
        {
            foreach (var change in plan.Changes)
            {
                var item = change.Measurement;
                RememberSweep(item.Output, item.Sweep);
                if (item.Sweep.AmbientDb is double noise) floor.Text = $"环境底噪  {noise:F1} dBFS";
                var row = rows.First(entry => entry.Id == item.Output.Id);
                row.Volume.Text = $"{change.TargetDb - item.Level.Db:0.00} dB";
                row.Volume.ToolTip = $"原 Windows 音量 {item.Level.Percent}%   ·   {item.Level.Db:F2} → {change.TargetDb:F2} dB";
                row.Delay.Text = $"{item.Output.DelayMs:0.00} → {change.Proposed.DelayMs:0.00}";
                row.Snr.Text = $"{item.Sweep.SignalToNoiseDb:0.0} dB";
                row.Eq.Text = $"{item.Sweep.Corrections.Length} 段";
                row.Eq.ToolTip = item.Sweep.Corrections.Length == 0 ? "没有可靠峰值或无空闲段" :
                    string.Join("\n", item.Sweep.Corrections.Select(band => $"{band.Frequency:0} Hz   {band.GainDb:F1} dB   Q {band.Q:0.##}"));
            }
        }

        void CommitOutputs(OutputSettings[] targets)
        {
            var routes = settings.Outputs.ToArray();
            foreach (var target in targets)
            {
                int index = Array.FindIndex(routes, item => item.Id == target.Id && item.DeviceId == target.DeviceId);
                if (index < 0) throw new InvalidOperationException("设备绑定已变化，无法写入校准。");
                routes[index] = target;
            }
            if (!Commit(settings with { Outputs = routes }, true))
                throw new InvalidOperationException("通道配置校验失败。");
        }

        void Change(bool restore)
        {
            var plan = restore ? applied : pending;
            if (plan == null) return;
            try
            {
                if (running || busy) throw new InvalidOperationException("请先停止主输出。");
                if (restore)
                {
                    plan.Restore(CommitOutputs);
                    applied = null;
                    Reset();
                    Feedback("已还原上次校准前的 Windows 设备音量、延迟和 EQ。", "Accent");
                }
                else
                {
                    plan.Apply(CommitOutputs);
                    applied = plan;
                    pending = null;
                    Display(plan);
                    Feedback("已应用校准。回到主界面，选中输出并打开「60 段调音」查看实测 dB。关闭窗口前可还原。", "Accent");
                }
            }
            catch (Exception error) { Feedback($"未能{(restore ? "还原" : "应用")} · {error.Message}", "Amber"); }
            UpdateButtons();
        }

        async Task Measure()
        {
            if (!start.IsEnabled || measuring != null || running || busy) return;
            var targets = Selected();
            Reset();
            using var request = new CancellationTokenSource();
            measuring = request;
            lostDevice = false;
            UpdateButtons();
            SetPeak(null);
            string step = "检查设备";
            Feedback("正在检查麦克风、分频和 Windows 设备音量…");
            var steps = new Progress<CalibrationStep>(item =>
            {
                if (request != measuring) return;
                progress.Maximum = item.Count;
                progress.Value = item.Index - 0.5;
                step = item.Title;
                if (item.AmbientDb is double noise) floor.Text = $"环境底噪  {noise:F1} dBFS";
                Feedback($"第 {item.Index} / {item.Count} 步   ·   {step}    请保持安静。", "Accent");
            });
            var meterProgress = new Progress<float>(value => { if (request == measuring) SetPeak(value); });
            try
            {
                var plan = await DelayCalibration.CalibrateAllAsync(targets, phoneMode ? null : microphone.SelectedValue as string,
                    phoneMode ? phone.Connected : null, (int)level.Value, steps, meterProgress, request.Token,
                    ambient.IsChecked == true);
                request.Token.ThrowIfCancellationRequested();
                pending = plan;
                progress.Value = progress.Maximum;
                Display(plan);
                Feedback("测量已完成，尚未更改设置。悬停查看电平和 EQ 详情，确认后点击「应用结果」。", "Accent");
                if (auto.IsChecked == true) Change(false);
            }
            catch (OperationCanceledException)
            {
                Feedback(lostDevice ? "设备已断开，测量停止。未更改设置。" : "已停止测量，未更改设置。");
            }
            catch (Exception error) { Feedback($"{step} 未完成 · {error.Message}", "Amber"); }
            finally
            {
                measuring = null;
                RebuildDevices();
                UpdateButtons();
            }
        }

        all.Click += (_, _) =>
        {
            foreach (var row in rows) row.Check.IsChecked = all.IsChecked == true;
            Reset();
        };
        auto.Click += (_, _) => UpdateButtons();
        ambient.Click += (_, _) => Reset();
        level.ValueChanged += (_, _) =>
        {
            db.Text = $"{level.Value:0} dBFS";
            db.Foreground = BrushFor(level.Value > -30 ? "Amber" : "Accent");
            Reset();
        };
        volumes.Click += (_, _) => { ShowDeviceVolumes(dialog); Reset(); };
        void OnPhoneChanged(float? value)
        {
            if (closed) return;
            if (phoneMode) SetPeak(value);
            UpdateButtons();
        }
        phone.Changed += OnPhoneChanged;
        microphone.SelectionChanged += (_, _) =>
        {
            if (rebuilding) return;
            phoneMode = microphone.SelectedIndex == 0;
            phone.Visibility = phoneMode ? Visibility.Visible : Visibility.Collapsed;
            SetPeak(null);
            Reset();
        };
        start.Click += async (_, _) => await Measure();
        apply.Click += (_, _) => Change(false);
        undo.Click += (_, _) => Change(true);
        close.Click += (_, _) =>
        {
            if (measuring == null) dialog.Close();
            else measuring.Cancel();
        };
        dialog.Closing += (_, closingArgs) =>
        {
            if (measuring == null) return;
            closingArgs.Cancel = true;
            measuring.Cancel();
        };
        RebuildDevices();
        DevicesChanged += RebuildDevices;
        try { dialog.ShowDialog(); }
        finally
        {
            closed = true;
            DevicesChanged -= RebuildDevices;
            measuring?.Cancel();
            phone.Changed -= OnPhoneChanged;
            input.Children.Remove(phone);
        }
    }
}
