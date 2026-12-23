using AudioDsp.Audio;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using static AudioDsp.Desktop.TuningPlotStyle;

namespace AudioDsp.Desktop;

internal static class TuningPlotStyle
{
    internal static readonly Brush Plot = ResponsePlot.MakeBrush("#0C1219");
    internal static readonly Brush Field = ResponsePlot.MakeBrush("#10161D");
    internal static readonly Brush Raised = ResponsePlot.MakeBrush("#28313C");
    internal static readonly Brush Text = ResponsePlot.MakeBrush("#E7EDF4");
    internal static readonly Brush Dim = ResponsePlot.MakeBrush("#A6B5C6");
    internal static readonly Brush Amber = ResponsePlot.ColorFor(2);
    internal static readonly Pen Frame = new(ResponsePlot.MakeBrush("#35404D"), 1);
    internal static readonly Pen MinorGrid = new(ResponsePlot.MakeBrush("#202C38"), 1);
    internal static readonly Pen MajorGrid = new(ResponsePlot.MakeBrush("#30404F"), 1);
    internal static readonly Pen Zero = new(ResponsePlot.MakeBrush("#617589"), 1.2);
    internal static readonly Pen Guide = new(Dim, 1) { DashStyle = DashStyles.Dash };
    internal static readonly Pen Measured = new(ResponsePlot.ColorFor(0), 2) { LineJoin = PenLineJoin.Round };
    internal static readonly Pen Predicted = new(ResponsePlot.ColorFor(1), 1.8)
    {
        DashStyle = new DashStyle([3, 2], 0), LineJoin = PenLineJoin.Round
    };
    internal static readonly Typeface Digits = new(Application.Current?.TryFindResource("Digits") as FontFamily ??
        new FontFamily("Consolas, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    internal static string Decibels(double db) => double.IsFinite(db)
        ? db.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) : "—";

    internal static string FrequencyLabel(double hz) => hz < 1000
        ? hz.ToString("0.#", CultureInfo.InvariantCulture)
        : (hz / 1000).ToString("0.###", CultureInfo.InvariantCulture) + "k";

    internal static double GridPixel(double position, double dpi) => (Math.Floor(position * dpi) + 0.5) / dpi;

    internal static Point TextOrigin(FormattedText label, double horizontal, double vertical, double anchor = 0.5)
    {
        double dpi = label.PixelsPerDip;
        return new Point(Math.Round((horizontal - label.Width * anchor) * dpi) / dpi,
            Math.Round((vertical - label.Height / 2) * dpi) / dpi);
    }

    internal static void DrawCurve(DrawingContext context, ResponsePoint[] points, Pen pen,
        Func<ResponsePoint, double> level, Func<int, double> horizontal, Func<double, double> vertical)
    {
        var path = new StreamGeometry();
        using (var geometry = path.Open())
        {
            bool connected = false;
            for (int index = 0; index < points.Length; index++)
            {
                double db = level(points[index]);
                if (!double.IsFinite(db))
                {
                    connected = false;
                    continue;
                }
                var position = new Point(horizontal(index), vertical(db));
                if (connected)
                    geometry.LineTo(position, true, true);
                else if (index + 1 == points.Length || !double.IsFinite(level(points[index + 1])))
                    context.DrawEllipse(pen.Brush, null, position, 2.5, 2.5);
                else
                    geometry.BeginFigure(position, false, false);
                connected = true;
            }
        }
        path.Freeze();
        context.DrawGeometry(null, pen, path);
    }
}

internal sealed class CalibrationPlot : FrameworkElement
{
    private static readonly Pen Marker = new(Plot, 1.5);
    private const double Left = 52;
    private const double Top = 30;
    private int low = 20;
    private int high = 20000;
    private double step = 6;
    private ResponsePoint[] data = [];
    private DrawingGroup? drawing;
    private Point? cursor;
    private double PlotWidth => ActualWidth - Left - 36;
    private double PlotHeight => ActualHeight - Top - 28;
    private double Horizontal(double hz) => Left + Math.Log(hz / low) / Math.Log((double)high / low) * PlotWidth;
    private double Vertical(double db) => Top + (2 - db / step) * PlotHeight / 4;

    internal void Refresh(int lowHz, int highHz, IReadOnlyList<ResponsePoint>? points)
    {
        if (lowHz <= 0 || highHz <= lowHz)
            (lowHz, highHz, points) = (20, 20000, null);
        low = lowHz;
        high = highHz;
        data = points?.Where(point => point.Frequency >= low && point.Frequency <= Math.BitIncrement(high))
            .OrderBy(point => point.Frequency).ToArray() ?? [];
        double peak = data.SelectMany(point => new[] { point.MeasuredDb, point.PredictedDb })
            .Where(double.IsFinite).Select(Math.Abs).DefaultIfEmpty().Max();
        step = Math.Max(6, Math.Ceiling(peak / 6) * 3);
        drawing = null;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Min(620, availableSize.Width), Math.Min(170, availableSize.Height));

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        drawing = null;
        base.OnRenderSizeChanged(sizeInfo);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        drawing = null;
        base.OnDpiChanged(oldDpi, newDpi);
    }

    private void Label(DrawingContext context, string text, double horizontal, double vertical, Brush? brush = null, double anchor = 0.5)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Digits,
            12, brush ?? Dim, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        context.DrawText(formatted, TextOrigin(formatted, horizontal, vertical, anchor));
    }

    private DrawingGroup BuildPlot()
    {
        var result = new DrawingGroup();
        using var context = result.Open();
        context.DrawRoundedRectangle(Plot, Frame, new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), 2, 2);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double right = Left + PlotWidth;
        Label(context, "dB", Left - 9, 14, anchor: 1);
        context.DrawLine(Measured, new(Left + 10, 14), new(Left + 34, 14));
        Label(context, "实测", Left + 40, 14, Measured.Brush, 0);
        context.DrawLine(Predicted, new(Left + 84, 14), new(Left + 108, 14));
        Label(context, "预测", Left + 114, 14, Predicted.Brush, 0);
        Label(context, "Hz", 17, Top + PlotHeight + 13);
        DrawFrequencyGrid(context, dpi);
        for (int index = -4; index <= 4; index++)
        {
            double gain = index * 0.5 * step;
            double ordinate = GridPixel(Vertical(gain), dpi);
            var grid = index == 0 ? Zero : index % 2 == 0 ? MajorGrid : MinorGrid;
            context.DrawLine(grid, new(Left - 4, ordinate), new(right, ordinate));
            if (index % 2 == 0)
                Label(context, gain.ToString("+0;-0;0", CultureInfo.InvariantCulture), Left - 9, ordinate, index == 0 ? Text : Dim, 1);
        }

        if (data.Any(point => double.IsFinite(point.MeasuredDb) || double.IsFinite(point.PredictedDb)))
        {
            double Pixel(int index) => Horizontal(data[index].Frequency);
            context.PushClip(new RectangleGeometry(new Rect(Left - 3, Top - 3, PlotWidth + 6, PlotHeight + 6)));
            DrawCurve(context, data, Measured, point => point.MeasuredDb, Pixel, Vertical);
            DrawCurve(context, data, Predicted, point => point.PredictedDb, Pixel, Vertical);
            context.Pop();
        }
        else
        {
            double center = Left + PlotWidth / 2;
            context.DrawRoundedRectangle(Field, Frame, new Rect(center - 58, Vertical(0) - 14, 116, 28), 2, 2);
            Label(context, data.Length == 0 ? "测量后显示频响" : "信噪比不足", center, Vertical(0));
        }
        return result;
    }

    private void DrawFrequencyGrid(DrawingContext context, double dpi)
    {
        double right = Left + PlotWidth;
        double bottom = Top + PlotHeight;
        void Tick(double hz, bool major)
        {
            double pixel = GridPixel(Horizontal(hz), dpi);
            context.DrawLine(major ? MajorGrid : MinorGrid, new(pixel, Top), new(pixel, major ? bottom + 4 : bottom));
            if (major) Label(context, FrequencyLabel(hz), pixel, bottom + 13);
        }

        Tick(low, true);
        double last = Left;
        double ratio = (double)high / low;
        double[] multiples = ratio > 6
            ? [1, 1.5, 2, 3, 4, 5, 6, 7, 8, 9]
            : [1, 1.2, 1.5, 1.8, 2, 2.5, 3, 4, 5, 6, 7, 8, 9];
        for (double decade = 1; decade < high; decade *= 10)
        {
            foreach (double multiple in multiples)
            {
                double hz = decade * multiple;
                if (hz <= low || hz >= high) continue;
                double pixel = Horizontal(hz);
                if (pixel - last < 6 || right - pixel < 6) continue;
                bool major = (ratio <= 30 || multiple is 1 or 2 or 5) && pixel - last >= 48 && right - pixel >= 48;
                Tick(hz, major);
                if (major) last = pixel;
            }
        }
        Tick(high, true);
    }

    protected override void OnRender(DrawingContext context)
    {
        if (PlotWidth < 140 || PlotHeight < 70) return;
        drawing ??= BuildPlot();
        context.DrawDrawing(drawing);
        if (cursor is not { } position || data.Length == 0 || !new Rect(Left, Top, PlotWidth, PlotHeight).Contains(position)) return;
        var nearest = data.MinBy(point => Math.Abs(Horizontal(point.Frequency) - position.X))!;
        double pixel = Horizontal(nearest.Frequency);
        context.DrawLine(Guide, new(pixel, Top), new(pixel, Top + PlotHeight));
        const double width = 146;
        double left = pixel + width + 12 <= ActualWidth ? pixel + 10 : Math.Max(2, pixel - width - 10);
        double top = Top + 6;
        context.DrawRoundedRectangle(Raised, Frame, new Rect(left, top, width, 66), 2, 2);
        Label(context, FormattableString.Invariant($"{nearest.Frequency:0.##} Hz"), left + 10, top + 13, Text, 0);

        void Value(string name, double db, Pen pen, double offset)
        {
            if (double.IsFinite(db))
            {
                double radius = pen == Measured ? 5 : 3.5;
                context.DrawEllipse(pen.Brush, Marker, new(pixel, Vertical(db)), radius, radius);
            }
            string value = double.IsFinite(db) ? $"{Decibels(db)} dB" : "无有效读数";
            Label(context, name, left + 10, top + offset, pen.Brush, 0);
            Label(context, value, left + width - 10, top + offset, double.IsFinite(db) ? pen.Brush : Dim, 1);
        }

        Value("实测", nearest.MeasuredDb, Measured, 33);
        Value("预测", nearest.PredictedDb, Predicted, 52);
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        cursor = args.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs args)
    {
        cursor = null;
        InvalidateVisual();
    }
}
