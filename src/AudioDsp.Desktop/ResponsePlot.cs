using AudioDsp.Core;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using System.Globalization;
using System.Numerics;
using static AudioDsp.Desktop.TuningPlotStyle;

namespace AudioDsp.Desktop;

public sealed class ResponsePlot : FrameworkElement
{
    internal static readonly Brush[] Colors = MakePalette("#55E0BE", "#B69AFF", "#FFB65C", "#5FBFFD", "#FD8594", "#E0EF84");
    private static readonly Brush Readout = MakeBrush("#1C2A37");
    private const double Left = 48;
    private const double Top = 16;
    private EngineSettings? settings;
    private int[] rates = [];
    private int selected;
    private bool sum;
    private Point? cursor;
    private double dragOffset;
    private DrawingGroup? drawing;
    private (Size Size, double Dpi) drawingLayout;
    private double PlotWidth => Math.Max(1, ActualWidth - Left - 35);
    private double PlotHeight => Math.Max(1, ActualHeight - Top - 28);
    private double Horizontal(double hz) => Left + Math.Log10(hz / 20) / 3 * PlotWidth;
    private double Frequency(double pixel) => 20 * Math.Pow(1000, Math.Clamp((pixel - Left) / PlotWidth, 0, 1));
    private double Vertical(double gain) => Top + (12 - gain) * PlotHeight / 60;
    private Rect Handle(double pixel) => new(Math.Clamp(pixel, Left + 40, Left + PlotWidth - 40) - 40, 3, 80, 20);
    internal event Action<double>? CrossoverMoved;

    internal static Brush MakeBrush(string color)
    {
        var result = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        result.Freeze();
        return result;
    }

    internal static Brush ColorFor(int index) => Colors[index % Colors.Length];
    private static Brush[] MakePalette(params string[] values) => values.Select(MakeBrush).ToArray();

    internal void Refresh(EngineSettings config, int index, bool showSum, DeviceInfo[] devices)
    {
        settings = config;
        selected = index;
        sum = showSum;
        rates = config.Outputs.Select(output =>
        {
            int rate = devices.FirstOrDefault(device => device.Id == output.DeviceId)?.SampleRate ?? 48000;
            return EngineSettings.StreamRate(rate);
        }).ToArray();
        drawing = null;
        Focusable = config.Mode == RoutingMode.Crossover;
        Cursor = config.Mode == RoutingMode.Crossover ? Cursors.SizeWE : Cursors.Cross;
        InvalidateVisual();
    }

    private void Label(DrawingContext context, string text, double horizontal, double vertical, Brush? brush = null, double anchor = 0.5)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Digits,
            12, brush ?? Dim, drawingLayout.Dpi);
        context.DrawText(formatted, TextOrigin(formatted, horizontal, vertical, anchor));
    }

    private static double Decibels(Complex value) => 20 * Math.Log10(Math.Max(1e-8, value.Magnitude));

    private void DrawGrid(DrawingContext context)
    {
        double right = Left + PlotWidth;
        double bottom = Top + PlotHeight;
        context.DrawRectangle(Plot, null, new Rect(RenderSize));
        foreach (double frequency in GraphicEq.Frequencies)
        {
            if (frequency is 50 or 100 or 200 or 500 or 1000 or 2000 or 5000 or 10000 or 20000) continue;
            double pixel = GridPixel(Horizontal(frequency), drawingLayout.Dpi);
            context.DrawLine(MinorGrid, new(pixel, Top), new(pixel, bottom));
            if (PlotWidth >= 1000 && frequency is 31.5 or 80 or 315 or 800 or 3150 or 8000)
                Label(context, FrequencyLabel(frequency), pixel, bottom + 15);
        }
        foreach (int frequency in new[] { 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000 })
        {
            double pixel = GridPixel(Horizontal(frequency), drawingLayout.Dpi);
            context.DrawLine(MajorGrid, new(pixel, Top), new(pixel, bottom + 4));
            Label(context, FrequencyLabel(frequency), pixel, bottom + 15);
        }
        Label(context, "Hz", Left - 18, bottom + 15, anchor: 1);
        for (int db = 12; db >= -48; db -= 6)
        {
            bool major = db % 12 == 0;
            if (!major && PlotHeight < 105) continue;
            double ordinate = GridPixel(Vertical(db), drawingLayout.Dpi);
            context.DrawLine(db == 0 ? Zero : major ? MajorGrid : MinorGrid, new(Left - 4, ordinate), new(right, ordinate));
            if (major || PlotHeight >= 170)
                Label(context, db == 0 ? "0 dB" : db.ToString("+0;-0"), Left - 10, ordinate, db == 0 ? Brushes.White : Dim, 1);
        }
    }

    private DrawingGroup BuildPlot()
    {
        var result = new DrawingGroup();
        using var context = result.Open();
        DrawGrid(context);
        if (settings == null)
            return result;
        int points = Math.Clamp((int)PlotWidth, 250, 2000);
        var combined = sum ? new Complex[points + 1] : null;
        var responses = new double[points + 1];
        bool anySolo = settings.Outputs.Any(output => output.Enabled && output.Solo);
        context.PushClip(new RectangleGeometry(new Rect(Left, Top - 1, PlotWidth, PlotHeight + 2)));
        foreach (int index in Enumerable.Range(0, settings.Outputs.Length).OrderBy(index => index == selected))
        {
            var output = settings.Outputs[index];
            bool audible = output.Enabled && !output.Muted && (!anySolo || output.Solo);
            for (int step = 0; step <= points; step++)
            {
                double frequency = 20 * Math.Pow(1000, (double)step / points);
                Complex response = DspResponse.Evaluate(output, rates[index], frequency, buffered: true);
                responses[step] = Decibels(response);
                if (audible && combined != null)
                    combined[step] += response;
            }
            context.PushOpacity(!audible ? 0.32 : selected == index ? 1 : 0.85);
            DrawCurve(context, responses, new Pen(ColorFor(index), selected == index ? 2.2 : 1.7), selected == index);
            context.Pop();
        }
        if (combined != null)
        {
            var pen = new Pen(Brushes.WhiteSmoke, 1.4) { DashStyle = DashStyles.Dash };
            DrawCurve(context, combined.Select(Decibels).ToArray(), pen, false);
        }
        context.Pop();
        if (settings.Mode == RoutingMode.Crossover)
        {
            double pixel = Horizontal(settings.CrossoverHz);
            var handle = Handle(pixel);
            double position = handle.Left + handle.Width / 2;
            context.DrawLine(new Pen(Amber, 1), new(pixel, Top), new(pixel, Top + PlotHeight));
            context.DrawRoundedRectangle(Amber, null, handle, 2, 2);
            Label(context, $"{settings.CrossoverHz:0} Hz", position, 13, Plot);
            var arrow = new Pen(Plot, 1);
            for (int side = -1; side <= 1; side += 2)
            {
                double edge = position + side * 35;
                context.DrawLine(arrow, new(edge - side * 3, 10), new(edge, 13));
                context.DrawLine(arrow, new(edge - side * 3, 16), new(edge, 13));
            }
        }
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
            var gradient = new LinearGradientBrush(Color.FromArgb(50, color.R, color.G, color.B), Color.FromArgb(2, color.R, color.G, color.B),
                new Point(0, Top), new Point(0, Top + PlotHeight)) { MappingMode = BrushMappingMode.Absolute };
            context.DrawGeometry(gradient, null, path);
        }
        context.DrawGeometry(null, pen, path);
    }

    protected override void OnRender(DrawingContext context)
    {
        if (PlotWidth < 100 || PlotHeight < 30) return;
        var layout = (RenderSize, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (drawing == null || drawingLayout != layout)
        {
            drawingLayout = layout;
            drawing = BuildPlot();
        }
        context.DrawDrawing(drawing);
        if (IsKeyboardFocused && settings?.Mode == RoutingMode.Crossover)
            context.DrawRoundedRectangle(null, new Pen(Text, 1), Handle(Horizontal(settings.CrossoverHz)), 2, 2);
        if (cursor is not { } position || settings == null || selected >= settings.Outputs.Length ||
            !IsMouseCaptured && (position.X < Left || position.X > Left + PlotWidth || position.Y > Top + PlotHeight)) return;
        double hz = IsMouseCaptured ? settings.CrossoverHz : Frequency(position.X);
        double level = Decibels(DspResponse.Evaluate(settings.Outputs[selected], rates[selected], hz, buffered: true));
        double pixel = Horizontal(hz);
        double ordinate = Vertical(Math.Clamp(level, -48, 12));
        context.DrawLine(Guide, new(pixel, Top), new(pixel, Top + PlotHeight));
        if (level is >= -48 and <= 12)
        {
            context.DrawLine(Guide, new(Left, ordinate), new(Left + PlotWidth, ordinate));
            context.DrawEllipse(Plot, new Pen(ColorFor(selected), 2), new(pixel, ordinate), 4, 4);
        }
        double center = pixel > ActualWidth - 215 ? pixel - 104 : pixel + 104;
        double baseline = ordinate < Top + PlotHeight / 2 ? Top + PlotHeight - 17 : Top + 18;
        context.DrawRoundedRectangle(Readout, new Pen(ColorFor(selected), 1), new Rect(center - 91, baseline - 12, 182, 24), 2, 2);
        Label(context, $"{hz:0.#} Hz   {level:+0.0;-0.0;0.0} dB", center, baseline, Brushes.White);
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs args)
    {
        base.OnIsKeyboardFocusedChanged(args);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        base.OnKeyDown(args);
        if (settings?.Mode != RoutingMode.Crossover || args.Key is not (Key.Left or Key.Right)) return;
        cursor = null;
        double change = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        CrossoverMoved?.Invoke(Math.Clamp(settings.CrossoverHz + (args.Key == Key.Right ? change : -change), 20, 20000));
        args.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        Point point = args.GetPosition(this);
        if (settings?.Mode != RoutingMode.Crossover || PlotWidth < 100 || point.X < Left || point.X > Left + PlotWidth || point.Y > Top + PlotHeight) return;
        double marker = Horizontal(settings.CrossoverHz);
        bool pressedHandle = Handle(marker).Contains(point);
        dragOffset = pressedHandle ? point.X - marker : 0;
        Focus();
        CaptureMouse();
        if (!pressedHandle) CrossoverMoved?.Invoke(Math.Round(Frequency(point.X)));
        args.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        cursor = args.GetPosition(this);
        if (IsMouseCaptured && args.LeftButton == MouseButtonState.Pressed)
            CrossoverMoved?.Invoke(Math.Round(Frequency(cursor.Value.X - dragOffset)));
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        cursor = null;
        InvalidateVisual();
        args.Handled = true;
    }
    protected override void OnMouseLeave(MouseEventArgs args)
    {
        cursor = null;
        InvalidateVisual();
    }
}
