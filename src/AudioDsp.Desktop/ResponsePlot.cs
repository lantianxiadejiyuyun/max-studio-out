using AudioDsp.Core;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using System.Globalization;
using System.Numerics;

namespace AudioDsp.Desktop;

public sealed class ResponsePlot : FrameworkElement
{
    internal static readonly Brush[] Colors = MakePalette("#5CE3BA", "#B69AFF", "#FFB867", "#5FBFFD", "#FD8594", "#E0EF84");
    private static readonly Brush Dim = MakeBrush("#98A3B6");
    private static readonly Pen GridLine = MakePen("#2C333E");
    private static readonly Pen Zero = MakePen("#506171");
    private static readonly Pen Guide = MakePen("#8898AD");
    private static readonly Typeface Font = new("Segoe UI");
    private const double Left = 38;
    private const double Top = 13;
    private EngineSettings? settings;
    private int[] rates = [];
    private int selected;
    private bool sum;
    private Point? cursor;
    private DrawingGroup? drawing;
    private double PlotWidth => Math.Max(1, ActualWidth - 61);
    private double PlotHeight => Math.Max(1, ActualHeight - 38);
    private double Horizontal(double hz) => Left + Math.Log10(hz / 20) / 3 * PlotWidth;
    private double Frequency(double pixel) => 20 * Math.Pow(1000, Math.Clamp((pixel - Left) / PlotWidth, 0, 1));
    private double Vertical(double gain) => Top + (12 - gain) * PlotHeight / 60;
    internal event Action<double>? CrossoverMoved;

    internal static Brush MakeBrush(string color)
    {
        var result = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        result.Freeze();
        return result;
    }

    internal static Brush ColorFor(int index) => Colors[index % Colors.Length];
    private static Brush[] MakePalette(params string[] values) => values.Select(MakeBrush).ToArray();
    private static Pen MakePen(string color) => new(MakeBrush(color), 1);

    internal void Refresh(EngineSettings config, int index, bool showSum, DeviceInfo[] devices)
    {
        settings = config;
        selected = index;
        sum = showSum;
        rates = config.Outputs.Select(output =>
        {
            int rate = devices.FirstOrDefault(device => device.Id == output.DeviceId)?.SampleRate ?? 48000;
            return rate is 44100 or 96000 ? rate : 48000;
        }).ToArray();
        drawing = null;
        Cursor = config.Mode == RoutingMode.Crossover ? Cursors.SizeWE : Cursors.Cross;
        InvalidateVisual();
    }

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

    private static double Decibels(Complex value) => 20 * Math.Log10(Math.Max(1e-8, value.Magnitude));

    private DrawingGroup BuildPlot()
    {
        var result = new DrawingGroup();
        using var context = result.Open();
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        foreach (int gain in new[] { 12, 0, -12, -24, -36, -48 })
        {
            double ordinate = Vertical(gain);
            context.DrawLine(gain == 0 ? Zero : GridLine, new(Left, ordinate), new(Left + PlotWidth, ordinate));
            Label(context, gain == 0 ? "0 dB" : gain.ToString("+0;-0"), Left - 8, ordinate - 8, anchor: 1);
        }
        foreach (int frequency in new[] { 20, 30, 50, 80, 100, 150, 200, 300, 500, 800, 1000, 1500, 2000, 3000, 5000, 8000, 10000, 15000, 20000 })
        {
            double pixel = Horizontal(frequency);
            context.DrawLine(GridLine, new(pixel, Top), new(pixel, Top + PlotHeight));
            if (frequency is 30 or 80 or 150 or 300 or 800 or 1500 or 3000 or 8000 or 15000) continue;
            Label(context, frequency >= 1000 ? $"{frequency / 1000}k" : frequency.ToString(), pixel, Top + PlotHeight + 6);
        }
        if (settings == null)
            return result;
        int points = Math.Clamp((int)PlotWidth, 250, 2000);
        var combined = new Complex[points + 1];
        var responses = new double[points + 1];
        bool anySolo = settings.Outputs.Any(output => output.Enabled && output.Solo);
        context.PushClip(new RectangleGeometry(new Rect(Left, Top - 1, PlotWidth, PlotHeight + 2)));
        for (int index = 0; index < settings.Outputs.Length; index++)
        {
            var output = settings.Outputs[index];
            bool audible = output.Enabled && !output.Muted && (!anySolo || output.Solo);
            for (int step = 0; step <= points; step++)
            {
                double frequency = 20 * Math.Pow(1000, (double)step / points);
                Complex response = DspResponse.Evaluate(output, rates[index], frequency, buffered: true);
                responses[step] = Decibels(response);
                if (audible)
                    combined[step] += response;
            }
            context.PushOpacity(!audible ? 0.25 : selected == index ? 1 : 0.8);
            DrawCurve(context, responses, new Pen(ColorFor(index), selected == index ? 2.4 : 1.8), selected == index);
            context.Pop();
        }
        if (sum)
        {
            var pen = new Pen(Brushes.WhiteSmoke, 1.4) { DashStyle = DashStyles.Dash };
            DrawCurve(context, combined.Select(Decibels).ToArray(), pen, false);
        }
        if (settings.Mode == RoutingMode.Crossover)
        {
            double pixel = Horizontal(settings.CrossoverHz);
            context.DrawLine(Guide, new(pixel, Top), new(pixel, Top + PlotHeight));
            double position = Math.Clamp(pixel, Left + 34, Left + PlotWidth - 34);
            context.DrawRoundedRectangle(MakeBrush("#354053"), null, new Rect(position - 33, Top, 66, 19), 4, 4);
            Label(context, $"{settings.CrossoverHz:0} Hz", position, Top + 1, Brushes.White);
        }
        context.Pop();
        return result;
    }

    private void DrawCurve(DrawingContext context, double[] data, Pen pen, bool fill)
    {
        var path = new StreamGeometry();
        using (var geometry = path.Open())
        {
            geometry.BeginFigure(new(Left, Vertical(data[0])), fill, false);
            for (int step = 1; step < data.Length; step++)
                geometry.LineTo(new(Left + step * PlotWidth / (data.Length - 1), Vertical(data[step])), true, true);
            if (fill)
            {
                geometry.LineTo(new(Left + PlotWidth, Top + PlotHeight), false, false);
                geometry.LineTo(new(Left, Top + PlotHeight), false, false);
            }
        }
        path.Freeze();
        if (fill)
        {
            var color = ((SolidColorBrush)pen.Brush).Color;
            var gradient = new LinearGradientBrush(Color.FromArgb(41, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B), 90);
            context.DrawGeometry(gradient, null, path);
        }
        context.DrawGeometry(null, pen, path);
    }

    protected override void OnRender(DrawingContext context)
    {
        if (PlotWidth < 100 || PlotHeight < 30) return;
        drawing ??= BuildPlot();
        context.DrawDrawing(drawing);
        if (cursor is not { } position || settings == null || selected >= settings.Outputs.Length) return;
        double hz = Frequency(position.X);
        double level = Decibels(DspResponse.Evaluate(settings.Outputs[selected], rates[selected], hz, buffered: true));
        double pixel = Horizontal(hz);
        context.DrawLine(Guide, new(pixel, Top), new(pixel, Top + PlotHeight));
        context.DrawEllipse(ColorFor(selected), new Pen(Brushes.White, 1), new(pixel, Vertical(Math.Clamp(level, -48, 12))), 3.5, 3.5);
        double center = pixel > ActualWidth - 155 ? pixel - 76 : pixel + 76;
        context.DrawRoundedRectangle(MakeBrush("#384153"), null, new Rect(center - 68, Top + 8, 136, 24), 5, 5);
        Label(context, $"{hz:0} Hz    {level:+0.0;-0.0;0.0} dB", center, Top + 12, Brushes.White);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        if (settings?.Mode != RoutingMode.Crossover) return;
        CaptureMouse();
        CrossoverMoved?.Invoke(Math.Round(Frequency(args.GetPosition(this).X)));
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        cursor = args.GetPosition(this);
        if (IsMouseCaptured && args.LeftButton == MouseButtonState.Pressed)
            CrossoverMoved?.Invoke(Math.Round(Frequency(cursor.Value.X)));
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args) => ReleaseMouseCapture();
    protected override void OnMouseLeave(MouseEventArgs args)
    {
        cursor = null;
        InvalidateVisual();
    }
}
