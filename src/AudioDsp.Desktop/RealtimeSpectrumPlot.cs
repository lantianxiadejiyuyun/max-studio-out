using AudioDsp.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AudioDsp.Desktop;

internal sealed class RealtimeSpectrumPlot : FrameworkElement
{
    private const double Left = 48;
    private const double Right = 10;
    private const double Top = 18;
    private const double Bottom = 25;
    private const double Floor = -90;
    private static readonly Pen Frame = new(TuningPlotStyle.Frame.Brush, 1);
    private static readonly Pen Grid = new(TuningPlotStyle.MinorGrid.Brush, 1);
    private static readonly Pen MajorGrid = new(TuningPlotStyle.MajorGrid.Brush, 1);
    private static readonly Pen LeftPen = new(ResponsePlot.ColorFor(0), 1.8) { LineJoin = PenLineJoin.Round };
    private static readonly Pen RightPen = new(ResponsePlot.ColorFor(1), 1.8) { LineJoin = PenLineJoin.Round };
    private double[] left = [];
    private double[] right = [];
    private bool active;
    private double leftPeak;
    private double rightPeak;

    internal RealtimeSpectrumPlot()
    {
        Height = 192;
        MinHeight = 150;
        SnapsToDevicePixels = true;
        IsHitTestVisible = false;
    }

    internal void Refresh(EngineStatus status, bool running)
    {
        active = running && status.Running && status.LeftSpectrumDb.Length > 0;
        left = active ? status.LeftSpectrumDb : [];
        right = active ? status.RightSpectrumDb : [];
        leftPeak = active ? status.LeftPeak : 0;
        rightPeak = active ? status.RightPeak : 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        double width = Math.Max(ActualWidth, 240);
        double height = Math.Max(ActualHeight, 150);
        var area = new Rect(0, 0, width, height);
        context.DrawRectangle(TuningPlotStyle.Plot, null, area);
        var chart = new Rect(Left, Top, Math.Max(1, width - Left - Right), Math.Max(1, height - Top - Bottom));
        context.DrawRectangle(null, Frame, chart);

        foreach (double db in new[] { 0, -30, -60, -90 })
        {
            double y = ToY(db, chart);
            context.DrawLine(db == 0 ? MajorGrid : Grid, new(chart.Left, y), new(chart.Right, y));
            DrawText(context, $"{db:0} dB", new Point(chart.Left - 7, y - 7), TuningPlotStyle.Dim, 10, 1);
        }

        foreach (double hz in new[] { 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000 })
        {
            double x = ToX(hz, chart);
            context.DrawLine(hz is 20 or 1000 or 20000 ? MajorGrid : Grid,
                new(x, chart.Top), new(x, chart.Bottom));
            string label = hz >= 1000 ? $"{hz / 1000:0.#}k" : hz.ToString("0", CultureInfo.InvariantCulture);
            DrawText(context, label, new Point(x, chart.Bottom + 5), TuningPlotStyle.Dim, 10, 0.5);
        }

        if (!active)
        {
            DrawText(context, "停止输出或等待播放数据", new Point(chart.Left + chart.Width / 2, chart.Top + chart.Height / 2 - 7),
                TuningPlotStyle.Dim, 12, 0.5);
            DrawText(context, "播放频谱 · DSP 后 · dBFS", new Point(chart.Left + 8, 4), TuningPlotStyle.Text, 11, 0);
            return;
        }

        DrawCurve(context, left, chart, LeftPen);
        DrawCurve(context, right, chart, RightPen);
        DrawText(context, "播放频谱 · DSP 后 · dBFS", new Point(chart.Left + 8, 4), TuningPlotStyle.Text, 11, 0);
        DrawText(context, $"L {Peak(leftPeak)}", new Point(chart.Right - 92, 4), LeftPen.Brush, 11, 0);
        DrawText(context, $"R {Peak(rightPeak)}", new Point(chart.Right - 44, 4), RightPen.Brush, 11, 0);
    }

    private static void DrawCurve(DrawingContext context, IReadOnlyList<double> values, Rect chart, Pen pen)
    {
        if (values.Count == 0) return;
        var geometry = new StreamGeometry();
        using (var figure = geometry.Open())
        {
            for (int index = 0; index < values.Count; index++)
            {
                double frequency = RealtimeSpectrumInfo.MinimumFrequencyHz *
                    Math.Pow(RealtimeSpectrumInfo.MaximumFrequencyHz / RealtimeSpectrumInfo.MinimumFrequencyHz,
                        (index + 0.5) / values.Count);
                double x = ToX(frequency, chart);
                double y = ToY(values[index], chart);
                if (index == 0) figure.BeginFigure(new Point(x, y), false, false);
                else figure.LineTo(new Point(x, y), true, false);
            }
        }
        geometry.Freeze();
        context.DrawGeometry(null, pen, geometry);
    }

    private static double ToX(double frequency, Rect chart) => chart.Left +
        Math.Clamp(Math.Log(frequency / RealtimeSpectrumInfo.MinimumFrequencyHz) /
            Math.Log(RealtimeSpectrumInfo.MaximumFrequencyHz / RealtimeSpectrumInfo.MinimumFrequencyHz), 0, 1) * chart.Width;

    private static double ToY(double db, Rect chart) => chart.Top +
        (0 - Math.Clamp(db, Floor, 0)) / -Floor * chart.Height;

    private static string Peak(double value) => value > 0.000001
        ? (20 * Math.Log10(value)).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)
        : "-∞";

    private static void DrawText(DrawingContext context, string text, Point origin, Brush brush, double size, double anchor)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            TuningPlotStyle.Digits, size, brush, VisualTreeHelper.GetDpi(Application.Current.MainWindow).PixelsPerDip);
        context.DrawText(formatted, new Point(origin.X - formatted.Width * anchor, origin.Y));
    }
}
