using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioDsp.Desktop;

internal sealed class CalibrationPlot : FrameworkElement
{
    private static readonly Pen Measured = new(ResponsePlot.ColorFor(0), 1.8);
    private static readonly Pen Predicted = new(ResponsePlot.ColorFor(1), 1.8) { DashStyle = DashStyles.Dash };
    private static readonly Pen GridLine = new(ResponsePlot.MakeBrush("#2C333E"), 1);
    private static readonly Pen Zero = new(ResponsePlot.MakeBrush("#506171"), 1);
    private static readonly Pen Guide = new(ResponsePlot.MakeBrush("#8898AD"), 1);
    private static readonly Brush Dim = ResponsePlot.MakeBrush("#A0AABC");
    private static readonly Brush Popup = ResponsePlot.MakeBrush("#252B35");
    private static readonly Typeface Font = new("Segoe UI, Microsoft YaHei UI");
    private const double Left = 48;
    private const double Top = 24;
    private int low = 20;
    private int high = 20000;
    private double step = 6;
    private AudioDsp.Audio.ResponsePoint[] data = [];
    private DrawingGroup? drawing;
    private Point? cursor;
    private double PlotWidth => ActualWidth - Left - 32;
    private double PlotHeight => ActualHeight - Top - 25;
    private double Horizontal(double hz) => Left + Math.Log(hz / low) / Math.Log((double)high / low) * PlotWidth;
    private double Vertical(double db) => Top + (2 - db / step) * PlotHeight / 4;

    internal void Refresh(int lowHz, int highHz, IReadOnlyList<AudioDsp.Audio.ResponsePoint>? points)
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

    private void Label(DrawingContext context, string text, double horizontal, double vertical, Brush? brush = null, double anchor = 0.5)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Font,
            11.5, brush ?? Dim, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        context.DrawText(formatted, new Point(horizontal - formatted.Width * anchor, vertical));
    }

    private DrawingGroup BuildPlot()
    {
        var result = new DrawingGroup();
        using var context = result.Open();
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        Label(context, "相对 dB", Left - 7, 0, anchor: 1);
        for (int index = -2; index <= 2; index++)
        {
            double gain = index * step;
            double ordinate = Vertical(gain);
            context.DrawLine(index == 0 ? Zero : GridLine, new(Left, ordinate), new(Left + PlotWidth, ordinate));
            Label(context, gain.ToString("+0;-0;0"), Left - 7, ordinate - 8, anchor: 1);
        }

        void Tick(double hz)
        {
            double pixel = Horizontal(hz);
            context.DrawLine(GridLine, new(pixel, Top), new(pixel, Top + PlotHeight));
            Label(context, hz % 1000 == 0 ? $"{hz / 1000}k" : $"{hz}", pixel, Top + PlotHeight + 6);
        }

        Tick(low);
        double last = Left;
        double[] multiples = ((double)high / low) switch
        {
            > 30 => [1, 2, 5],
            > 6 => [1, 1.5, 2, 3, 4, 5, 6, 8],
            _ => [1, 1.2, 1.5, 1.8, 2, 2.5, 3, 4, 5, 6, 7, 8, 9]
        };
        for (double decade = 1; decade < high; decade *= 10)
        {
            foreach (double multiple in multiples)
            {
                double hz = decade * multiple;
                if (hz <= low || hz >= high) continue;
                double pixel = Horizontal(hz);
                if (pixel - last < 44 || Left + PlotWidth - pixel < 44) continue;
                Tick(hz);
                last = pixel;
            }
        }
        Tick(high);
        Label(context, "Hz", ActualWidth - 1, Top + PlotHeight + 6, anchor: 1);
        if (data.Any(point => double.IsFinite(point.MeasuredDb) || double.IsFinite(point.PredictedDb)))
        {
            DrawCurve(context, Measured, point => point.MeasuredDb);
            DrawCurve(context, Predicted, point => point.PredictedDb);
        }
        else
        {
            double center = Left + PlotWidth / 2;
            context.DrawRoundedRectangle(Popup, null, new Rect(center - 58, Vertical(0) - 13, 116, 26), 5, 5);
            Label(context, data.Length == 0 ? "测量后显示频响" : "信噪比不足", center, Vertical(0) - 8);
        }
        return result;
    }

    private void DrawCurve(DrawingContext context, Pen pen, Func<AudioDsp.Audio.ResponsePoint, double> level)
    {
        var path = new StreamGeometry();
        using (var geometry = path.Open())
        {
            bool connected = false;
            for (int index = 0; index < data.Length; index++)
            {
                double db = level(data[index]);
                if (!double.IsFinite(db))
                {
                    connected = false;
                    continue;
                }
                var position = new Point(Horizontal(data[index].Frequency), Vertical(db));
                if (connected)
                    geometry.LineTo(position, true, true);
                else if (index + 1 == data.Length || !double.IsFinite(level(data[index + 1])))
                    context.DrawEllipse(pen.Brush, null, position, 2, 2);
                else
                    geometry.BeginFigure(position, false, false);
                connected = true;
            }
        }
        path.Freeze();
        context.DrawGeometry(null, pen, path);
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
        double left = pixel + 138 <= ActualWidth ? pixel + 10 : Math.Max(0, pixel - 138);
        context.DrawRoundedRectangle(Popup, GridLine, new Rect(left, Top + 5, 128, 60), 5, 5);
        Label(context, $"{nearest.Frequency:0.##} Hz", left + 10, Top + 9, Brushes.White, 0);

        void Value(string name, double db, Pen pen, double offset)
        {
            if (double.IsFinite(db))
                context.DrawEllipse(pen.Brush, null, new(pixel, Vertical(db)), 3.5, 3.5);
            string value = double.IsFinite(db) ? $"{db:+0.0;-0.0;0.0} dB" : "信噪比不足";
            Label(context, $"{name}   {value}", left + 10, Top + offset, pen.Brush, 0);
        }

        Value("实测", nearest.MeasuredDb, Measured, 27);
        Value("预测", nearest.PredictedDb, Predicted, 44);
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
