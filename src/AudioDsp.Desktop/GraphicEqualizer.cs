using AudioDsp.Audio;
using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace AudioDsp.Desktop;

internal sealed class GraphicEqualizer : StackPanel
{
    private readonly GraphicEqPlot chart = new();
    private readonly CalibrationPlot detail = new() { Visibility = Visibility.Collapsed };
    private readonly ScrollViewer scroller;
    private readonly TextBlock heading = new()
    {
        FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 12, 0)
    };
    private readonly TextBlock help = new()
    {
        FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock readout = new()
    {
        FontFamily = TuningPlotStyle.Digits.FontFamily, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 8, 0)
    };
    private readonly Run frequency = new() { Foreground = TuningPlotStyle.Text, FontWeight = FontWeights.SemiBold };
    private readonly Run measured = new() { Foreground = TuningPlotStyle.Measured.Brush };
    private readonly Run predicted = new() { Foreground = TuningPlotStyle.Predicted.Brush };
    private readonly Run gain = new() { Foreground = TuningPlotStyle.Amber };
    private readonly Button reset = new() { Content = "60 段归零", ToolTip = "仅将这一路的 60 段调音恢复为 0 dB" };
    private readonly Button toggle = new() { Content = "频响详情", Margin = new Thickness(0, 0, 7, 0) };
    private OutputSettings? route;
    private SweepTrace? trace;
    private bool preview;
    internal event Action<double[]>? Edited;

    internal GraphicEqualizer()
    {
        Margin = new Thickness(0, 11, 0, 0);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(heading);
        DockPanel.SetDock(reset, Dock.Right);
        DockPanel.SetDock(toggle, Dock.Right);
        header.Children.Add(reset);
        header.Children.Add(toggle);
        readout.Inlines.Add(frequency);
        readout.Inlines.Add(measured);
        readout.Inlines.Add(predicted);
        readout.Inlines.Add(gain);
        header.Children.Add(new Border
        {
            BorderBrush = TuningPlotStyle.Frame.Brush, BorderThickness = new Thickness(1, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Child = readout
        });
        Children.Add(header);
        scroller = new ScrollViewer
        {
            Content = chart, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroller.ScrollChanged += (_, args) => chart.SetScrollOffset(args.HorizontalOffset);
        detail.Height = chart.Height;
        Children.Add(scroller);
        Children.Add(detail);
        help.Foreground = (Brush)FindResource("Dim");
        Children.Add(help);
        chart.ReadoutChanged += text =>
        {
            if (detail.Visibility == Visibility.Visible || route == null) return;
            var reading = chart.Readout;
            frequency.Text = reading.Frequency.PadRight(8);
            measured.Text = reading.Measurement.Length == 0 ? "" : "   " + reading.Measurement;
            predicted.Text = reading.Prediction.Length == 0 ? "" : "   " + reading.Prediction;
            gain.Text = "   " + reading.Gain;
            readout.ToolTip = text;
        };
        chart.Edited += values => Edited?.Invoke(values);
        reset.Click += (_, _) => Edited?.Invoke(new double[GraphicEq.Count]);
        toggle.Click += (_, _) => ShowDetail(detail.Visibility != Visibility.Visible);
    }

    internal void Refresh(OutputSettings? output, SweepTrace? measurement, bool showSuggestions = false)
    {
        route = output;
        trace = output == null ? null : measurement;
        preview = showSuggestions;
        reset.IsEnabled = output != null && output.GraphicEqDb.Any(value => value != 0);
        chart.IsEnabled = output != null;
        toggle.Visibility = trace == null ? Visibility.Collapsed : Visibility.Visible;
        ShowDetail(detail.Visibility == Visibility.Visible);
    }

    private void ShowDetail(bool show)
    {
        bool expanded = show && trace != null && route != null;
        scroller.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        detail.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        heading.Text = expanded ? "相对频响" : "60 段调音";
        toggle.Content = expanded ? "返回调音" : "频响详情";
        if (expanded || route == null)
        {
            measured.Text = predicted.Text = gain.Text = "";
            readout.ToolTip = null;
        }
        if (expanded)
        {
            var points = trace!.Project(route!, preview, false);
            int low = (int)Math.Round(points[0].Frequency);
            int high = (int)Math.Round(points[^1].Frequency);
            detail.Refresh(low, high, points);
            frequency.Text = $"{low} – {high} Hz";
            predicted.Text = preview ? "   预测基于建议校正" : "   预测基于当前设置";
            help.Text = "移动鼠标查看各频点的相对电平。实测以通带中位值为 0 dB，重新扫频可验证实际效果。";
            return;
        }
        chart.Refresh(route?.GraphicEqDb ?? new double[GraphicEq.Count], trace?.Project(route!, preview, true) ?? [], preview);
        if (route == null) frequency.Text = "请选择输出设备";
        help.Text = "上下拖动推子，双击归零。← → 选段，↑ ↓ 微调 0.1 dB，按住 Shift 调整 1 dB。  " +
            (trace == null ? "提升增益前请留出音量余量。" : "实测以通带中位值为 0 dB。— 表示无读数，▲ ▼ 表示超出量程。");
    }
}

public partial class MainWindow
{
    private readonly Dictionary<(string RouteId, SweepChannel Channel), SweepTrace> sweepTraces = [];
    private static double TuningWidth => Math.Min(1180, SystemParameters.WorkArea.Width - 24);

    private void RememberSweep(OutputSettings output, SweepResult measurement)
    {
        if (measurement.Points.Length > 1)
            sweepTraces[(output.Id, measurement.Channel)] = new SweepTrace(output, measurement);
    }

    private SweepTrace? LastSweep(OutputSettings? route, SweepChannel channel = SweepChannel.Stereo)
    {
        if (route == null || !sweepTraces.TryGetValue((route.Id, channel), out var trace)) return null;
        int rate = Available.FirstOrDefault(device => device.Id == route.DeviceId)?.SampleRate ?? 0;
        return trace.Matches(route, rate) ? trace : null;
    }

    private bool SetGraphicEq(OutputSettings route, double[] gains)
    {
        var outputs = settings.Outputs.ToArray();
        int slot = Array.FindIndex(outputs, item => item.Id == route.Id && item.DeviceId == route.DeviceId);
        if (slot < 0) return false;
        outputs[slot] = outputs[slot] with { GraphicEqDb = gains };
        return Commit(settings with { Outputs = outputs });
    }

    private void OpenGraphicEq(object sender, RoutedEventArgs args)
    {
        if (!ready || busy) return;
        var original = Current;
        var dialog = new ToolWindow(this, $"图示均衡  ·  {original.Name}", TuningWidth);
        var note = dialog.Note("");
        var editor = new GraphicEqualizer();
        dialog.Body.Children.Add(editor);
        var undo = dialog.ActionButton("还原调音");
        dialog.ActionButton("完成", (_, _) => dialog.Close(), true);
        void Refresh()
        {
            var trace = LastSweep(Current);
            editor.Refresh(Current, trace);
            note.Text = $"{Current.DeviceName}    ·    调节即时生效    ·    " +
                (trace == null ? "扫频后可查看各频段的实测 dB" : "显示本次运行中最近一次扫频，预测值随调音更新");
            undo.IsEnabled = !Current.GraphicEqDb.SequenceEqual(original.GraphicEqDb);
        }
        void Change(double[] values)
        {
            if (SetGraphicEq(original, values)) Refresh();
        }
        editor.Edited += Change;
        undo.Click += (_, _) => Change(original.GraphicEqDb);
        Refresh();
        DevicesChanged += Refresh;
        try { dialog.ShowDialog(); }
        finally { DevicesChanged -= Refresh; }
    }
}
