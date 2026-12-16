using AudioDsp.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private readonly List<TextBlock> diagnosticValues = [];
    private Slider? crossoverSlider;
    private TextBox? crossoverNumber;
    private bool syncingCrossover;
    private static readonly string[] ChannelNames = ["立体声", "左声道", "右声道", "单声道混合"];
    private static readonly string[] FilterNames = ["Linkwitz-Riley", "Butterworth"];

    private void TabClicked(object sender, RoutedEventArgs args)
    {
        page = sender == EqPage ? 1 : sender == SyncPage ? 2 : 0;
        BuildEditor();
    }

    private void BuildEditor()
    {
        FilterPage.IsChecked = page == 0;
        EqPage.IsChecked = page == 1;
        SyncPage.IsChecked = page == 2;
        crossoverSlider = null;
        crossoverNumber = null;
        diagnosticValues.Clear();
        Editor.Children.Clear();
        Editor.RowDefinitions.Clear();
        if (page == 1) BuildEqualizer();
        else if (page == 2) BuildDiagnostics();
        else BuildParameters();
    }

    private Grid NewRow(params double[] widths)
    {
        var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
        foreach (var width in widths)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        Grid.SetRow(row, Editor.RowDefinitions.Count);
        Editor.RowDefinitions.Add(new RowDefinition());
        Editor.Children.Add(row);
        return row;
    }

    private static TItem Put<TItem>(Grid grid, int column, TItem item, double margin = 7) where TItem : FrameworkElement
    {
        item.VerticalAlignment = VerticalAlignment.Center;
        item.Margin = new Thickness(0, 0, column < grid.ColumnDefinitions.Count - 1 ? margin : 0, 0);
        Grid.SetColumn(item, column);
        grid.Children.Add(item);
        return item;
    }

    private TextBlock Caption(string text) => new() { Text = text, Style = (Style)FindResource("Caption") };

    private static ComboBox Selector(string[] items, int selectedIndex, Action<int> changed)
    {
        var selector = new ComboBox { ItemsSource = items, SelectedIndex = selectedIndex, MinHeight = 29, FontSize = 12.5 };
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedIndex >= 0) changed(selector.SelectedIndex);
        };
        return selector;
    }

    private static string Format(double number, int digits) => number.ToString($"F{digits}", CultureInfo.InvariantCulture);

    private TextBox Number(double value, double min, double max, int digits, Action<double> changed)
    {
        var input = new TextBox
        {
            Text = Format(value, digits), HorizontalContentAlignment = HorizontalAlignment.Right,
            MinHeight = 27, FontSize = 13, MaxLength = 10, Padding = new Thickness(5, 2, 5, 2),
            ToolTip = $"{min} ～ {max}    回车确认，↑ ↓ 微调"
        };
        string confirmed = input.Text;
        void Apply(double offset)
        {
            if (loading || !input.IsLoaded) return;
            if (!double.TryParse(input.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double entered) ||
                !double.IsFinite(entered))
            {
                input.Text = confirmed;
                Notify("请输入有效数字。", true);
                return;
            }
            double next = Math.Round(Math.Clamp(entered + offset, min, max), digits);
            string formatted = Format(next, digits);
            bool dirty = confirmed != formatted;
            confirmed = formatted;
            input.Text = formatted;
            if (dirty) changed(next);
        }
        input.GotKeyboardFocus += (_, _) => input.SelectAll();
        input.LostKeyboardFocus += (_, _) => Apply(0);
        input.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) input.Text = confirmed;
            else if (args.Key == Key.Enter) Apply(0);
            else if (args.Key is Key.Up or Key.Down)
                Apply((args.Key == Key.Up ? 1 : -1) * Math.Pow(10, -digits) * (Keyboard.Modifiers == ModifierKeys.Shift ? 10 : 1));
            else return;
            args.Handled = true;
        };
        input.TextChanged += (_, _) => { if (!input.IsKeyboardFocusWithin) confirmed = input.Text; };
        return input;
    }

    private Slider Fader(double min, double max, double initial, double step)
    {
        return new Slider
        {
            Minimum = min, Maximum = max, Value = initial, Foreground = ResponsePlot.ColorFor(selected),
            TickFrequency = step, IsSnapToTickEnabled = step > 0, SmallChange = step > 0 ? step : 0.0001,
            LargeChange = (max - min) / 10
        };
    }

    private void Pair(Grid row, int column, double value, double minimum, double maximum, int digits,
        Action<double> onChange, bool logarithmic = false, bool linked = false)
    {
        double ToSlider(double raw) => logarithmic ? Math.Log10(raw + 1) : raw;
        double FromSlider(double raw) => logarithmic ? Math.Pow(10, raw) - 1 : raw;
        var slider = Put(row, column, Fader(ToSlider(minimum), ToSlider(maximum), ToSlider(value), logarithmic ? 0 : Math.Pow(10, -digits)), 13);
        bool setting = false;
        var input = Put(row, column + 1, Number(value, minimum, maximum, digits, next =>
        {
            setting = true;
            slider.Value = ToSlider(next);
            setting = false;
            onChange(next);
        }));
        slider.ValueChanged += (_, _) =>
        {
            if (setting || syncingCrossover || loading) return;
            double next = Math.Round(FromSlider(slider.Value), digits);
            string text = Format(next, digits);
            if (input.Text == text) return;
            input.Text = text;
            onChange(next);
        };
        if (linked)
        {
            crossoverSlider = slider;
            crossoverNumber = input;
        }
    }

    private void SetCrossover(double hz)
    {
        if (settings.Mode != RoutingMode.Crossover || settings.CrossoverHz == hz) return;
        Commit(Routing.SetMode(settings, RoutingMode.Crossover, hz));
        syncingCrossover = true;
        if (crossoverSlider != null) crossoverSlider.Value = Math.Log10(settings.CrossoverHz + 1);
        if (crossoverNumber != null) crossoverNumber.Text = Format(settings.CrossoverHz, 0);
        syncingCrossover = false;
    }

    private void BuildParameters()
    {
        bool linked = settings.Mode == RoutingMode.Crossover && selected < 2;
        var gain = NewRow(78, 0, 78, 40, 51, 134);
        Put(gain, 0, Caption("软件增益"));
        Pair(gain, 1, Current.GainDb, -60, 12, 1, value => UpdateCurrent(Current with { GainDb = value }));
        Put(gain, 3, Caption("dB"));
        Put(gain, 4, Caption("声道"));
        var channel = Put(gain, 5, Selector(ChannelNames, (int)Current.Channel, index =>
            UpdateCurrent(Current with { Channel = (ChannelMode)index }, true, true)));
        channel.IsEnabled = !linked;
        var delay = NewRow(78, 0, 78, 40, 59, 64, 62);
        Put(delay, 0, Caption("延迟补偿"));
        Pair(delay, 1, Current.DelayMs, 0, 2000, 2, value => UpdateCurrent(Current with { DelayMs = value }), true);
        Put(delay, 3, Caption("ms"));
        foreach ((int column, string label, double amount) in new[] { (4, "−0.1", -0.1), (5, "+0.1", 0.1), (6, "归零", 0d) })
        {
            var adjust = Put(delay, column, new Button { Content = label, Padding = new Thickness(3), MinHeight = 28, FontSize = 12 });
            adjust.Click += (_, _) =>
            {
                UpdateCurrent(Current with { DelayMs = amount == 0 ? 0 : Math.Round(Math.Clamp(Current.DelayMs + amount, 0, 2000), 2) });
                BuildEditor();
            };
        }
        if (linked)
        {
            var crossover = NewRow(78, 0, 78, 40, 185);
            Put(crossover, 0, Caption("分频点"));
            Pair(crossover, 1, settings.CrossoverHz, 20, 20000, 0, SetCrossover, true, true);
            Put(crossover, 3, Caption("Hz"));
            Put(crossover, 4, Caption("Linkwitz-Riley    24 dB/oct"));
            var choices = NewRow(78, 0, 0, 0, 0, 0, 0);
            Put(choices, 0, Caption("常用频率"));
            int column = 1;
            foreach (int hz in new[] { 50, 60, 80, 100, 120, 150 })
            {
                var button = Put(choices, column++, new Button { Content = $"{hz} Hz", MinHeight = 28, FontSize = 12, Padding = new Thickness(3) });
                button.Click += (_, _) => SetCrossover(hz);
            }
            Put(NewRow(0), 0, Caption(selected == 0
                ? "第一路主箱 · 立体声高通。第二路低音将同步更新，拖动图表即可改变分频点。"
                : "第二路低音 · 左右平均后低通。切换到自定义模式可独立设置滤波器和声道。"));
        }
        else
        {
            BuildFilter(true);
            BuildFilter(false);
            var footer = NewRow(0, 110);
            Put(footer, 0, Caption("同时启用高通和低通可组成带通。斜率单位为 dB/oct。"));
            var reset = Put(footer, 1, new Button { Content = "重置此路 DSP", FontSize = 12, MinHeight = 27, Padding = new Thickness(3) });
            reset.Click += (_, _) =>
            {
                var route = Current;
                UpdateCurrent(new OutputSettings
                {
                    Id = route.Id, Name = route.Name, DeviceId = route.DeviceId, DeviceName = route.DeviceName,
                    Enabled = route.Enabled, Muted = route.Muted, Solo = route.Solo
                }, true);
            };
        }
    }

    private void BuildFilter(bool high)
    {
        var row = NewRow(78, 0, 78, 40, 138, 76);
        FilterSpec Spec() => high ? Current.HighPass : Current.LowPass;
        var filter = Spec();
        void Change(FilterSpec next, bool refresh)
        {
            bool custom = settings.Mode == RoutingMode.Mirror;
            UpdateCurrent(high ? Current with { HighPass = next } : Current with { LowPass = next }, refresh || custom, custom);
        }
        var toggle = Put(row, 0, new CheckBox { Content = high ? "高通" : "低通", IsChecked = filter.Enabled });
        toggle.Click += (_, _) =>
        {
            var next = Spec() with { Enabled = toggle.IsChecked == true };
            if (next.Enabled && high && Current.LowPass.Enabled && next.Frequency >= Current.LowPass.Frequency)
                next = next with { Frequency = Math.Max(20, Math.Round(Current.LowPass.Frequency / 2)) };
            if (next.Enabled && !high && Current.HighPass.Enabled && next.Frequency <= Current.HighPass.Frequency)
                next = next with { Frequency = Math.Min(20000, Math.Round(Current.HighPass.Frequency * 2)) };
            Change(next, true);
        };
        Pair(row, 1, filter.Frequency, 20, 20000, 0, frequency => Change(Spec() with { Frequency = frequency }, false), true);
        Put(row, 3, Caption("Hz"));
        Put(row, 4, Selector(FilterNames, (int)filter.Type, index =>
        {
            int slope = index == 0 && Spec().Slope is 6 or 18 ? 24 : Spec().Slope;
            Change(Spec() with { Type = (FilterType)index, Slope = slope }, true);
        }));
        int[] slopes = filter.Type == FilterType.LinkwitzRiley ? [12, 24, 36, 48] : [6, 12, 18, 24, 36, 48];
        Put(row, 5, Selector(slopes.Select(value => value.ToString()).ToArray(), Array.IndexOf(slopes, filter.Slope),
            index => Change(Spec() with { Slope = slopes[index] }, false)));
        foreach (UIElement child in row.Children)
            if (Grid.GetColumn(child) != 0) child.IsEnabled = filter.Enabled;
    }

    private void BuildEqualizer()
    {
        var header = NewRow(70, 114, 0, 82, 75);
        Put(header, 0, Caption("启用"));
        Put(header, 1, Caption("中心频率 Hz"));
        Put(header, 2, Caption("增益 dB"));
        Put(header, 3, Caption("Q 值"));
        var reset = Put(header, 4, new Button { Content = "重置", MinHeight = 23, Padding = new Thickness(1), FontSize = 12 });
        reset.Click += (_, _) => UpdateCurrent(Current with { Eq = OutputSettings.DefaultEq() }, true);
        for (int index = 0; index < Current.Eq.Length; index++)
        {
            int slot = index;
            var band = Current.Eq[slot];
            var row = NewRow(70, 114, 0, 76, 82, 75);
            void Change(EqBand next)
            {
                var bands = Current.Eq.ToArray();
                bands[slot] = next;
                UpdateCurrent(Current with { Eq = bands });
            }
            var check = Put(row, 0, new CheckBox { Content = (index + 1).ToString("00"), IsChecked = band.Enabled });
            check.Click += (_, _) => Change(Current.Eq[slot] with { Enabled = check.IsChecked == true });
            Put(row, 1, Number(band.Frequency, 20, 20000, 0, frequency => Change(Current.Eq[slot] with { Frequency = frequency })));
            Pair(row, 2, band.GainDb, -18, 18, 1, value => Change(Current.Eq[slot] with { GainDb = value }));
            Put(row, 4, Number(band.Q, 0.1, 20, 2, quality => Change(Current.Eq[slot] with { Q = quality })));
            Put(row, 5, Caption("峰值 EQ"));
        }
    }

    private void BuildDiagnostics()
    {
        string[] labels = ["输出状态", "播放峰值", "缓冲水位", "速率校正", "缓冲欠载", "缓冲溢出"];
        for (int index = 0; index < labels.Length; index += 2)
        {
            var row = NewRow(85, 0, 85, 0);
            for (int side = 0; side < 2; side++)
            {
                Put(row, side * 2, Caption(labels[index + side]));
                diagnosticValues.Add(Put(row, side * 2 + 1, new TextBlock
                {
                    FontSize = 15, Foreground = ResponsePlot.ColorFor(selected), TextTrimming = TextTrimming.CharacterEllipsis
                }));
            }
        }
        var buffer = NewRow(85, 0, 73, 38);
        Put(buffer, 0, Caption("目标缓冲"));
        Pair(buffer, 1, settings.BufferMs, 20, 200, 0, value => Commit(settings with { BufferMs = (int)value }));
        Put(buffer, 3, Caption("ms"));
        buffer.IsEnabled = !running && !busy;
        var note = Put(NewRow(0), 0, Caption(""));
        note.TextWrapping = TextWrapping.Wrap;
        diagnosticValues.Add(note);
        UpdateDiagnostics(host.Status);
    }

    private void UpdateDiagnostics(EngineStatus snapshot)
    {
        if (diagnosticValues.Count < 7) return;
        var status = running ? snapshot.Routes.FirstOrDefault(route => route.Id == Current.Id) : null;
        string peak = status?.Peak > 0.00001 ? $"{20 * Math.Log10(status.Peak):0.0} dBFS" : "−∞ dBFS";
        diagnosticValues[0].Text = status?.Message ?? "未运行";
        diagnosticValues[0].ToolTip = diagnosticValues[0].Text;
        diagnosticValues[1].Text = status?.Clipped == true ? "削波保护" : peak;
        diagnosticValues[2].Text = $"{status?.BufferedMs ?? 0:0.0} ms";
        diagnosticValues[3].Text = $"{status?.DriftPpm ?? 0:+0.0;-0.0;0.0} ppm";
        diagnosticValues[4].Text = $"{status?.Underruns ?? 0} 次";
        diagnosticValues[5].Text = $"{status?.Overruns ?? 0} 次";
        string tracking = status != null && double.IsFinite(status.AlignmentErrorMs)
            ? $"设备时钟偏差 {status.AlignmentErrorMs:+0.00;-0.00;0.00} ms" : "缓冲水位跟踪";
        diagnosticValues[6].Text = running
            ? $"{tracking}  ·  输入断点 {snapshot.Discontinuities} 次  ·  平滑跳变 {snapshot.SmoothedCuts} 次。读数不含声学延迟。"
            : "切歌保护已启用，预读约 5 ms。目标缓冲对所有设备生效，请停机后调节。";
    }
}
