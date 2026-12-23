using AudioDsp.Audio;
using AudioDsp.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using static AudioDsp.Desktop.TuningPlotStyle;

namespace AudioDsp.Desktop;

internal sealed class GraphicEqPlot : FrameworkElement
{
    private const double Left = 64;
    private const double Right = 8;
    private const double Top = 15;
    private const double RowHeight = 22;
    private const double Limit = GraphicEq.LimitDb;
    private static readonly Brush Selected = ResponsePlot.MakeBrush("#263442");
    private static readonly Brush Slot = ResponsePlot.MakeBrush("#060B10");
    private static readonly Brush Header = ResponsePlot.MakeBrush("#1B2129");
    private static readonly Pen Track = new(ResponsePlot.MakeBrush("#3B4959"), 1);
    private static readonly Pen HandleEdge = new(Slot, 1.5);
    private static readonly Pen HandleMark = new(ResponsePlot.MakeBrush("#673E18"), 1.2);
    private static readonly Pen HandleLight = new(ResponsePlot.MakeBrush("#FFDBA5"), 1);
    private static readonly Pen Highlight = new(Amber, 1);
    private readonly Dictionary<Point, (string Value, Brush Ink, DrawingGroup Drawing)> labels = [];
    private (Size Size, double Table, double Dpi) labelLayout;
    private double[] gains = new double[GraphicEq.Count];
    private ResponsePoint[] levels = [];
    private int selected = 16;
    private int hover = -1;
    private double dragOffset;
    private double dragStart;
    private double scrollOffset;
    private bool suggestions;
    private double Column => (ActualWidth - Left - Right) / GraphicEq.Count;
    private double TableTop => ActualHeight - (levels.Length == 0 ? 2 : 4) * RowHeight;
    private double Bottom => TableTop - 14;
    private double Center(int index) => Left + (index + 0.5) * Column;
    private double Vertical(double db) => Top + (Limit - db) / (2 * Limit) * (Bottom - Top);
    private int Active => IsMouseCaptured || hover < 0 ? selected : hover;
    internal (string Frequency, string Measurement, string Prediction, string Gain) Readout { get; private set; }
    internal event Action<double[]>? Edited;
    internal event Action<string>? ReadoutChanged;

    internal GraphicEqPlot()
    {
        Focusable = true;
        MinWidth = Left + GraphicEq.Count * 34 + Right;
        Height = 274;
        Cursor = Cursors.SizeNS;
    }

    internal void SetScrollOffset(double offset)
    {
        if (scrollOffset == offset) return;
        scrollOffset = offset;
        InvalidateVisual();
    }

    internal void Refresh(double[] values, ResponsePoint[] readings, bool preview)
    {
        if (levels.Length == 0 && readings.Length > 0)
        {
            int strongest = Array.FindIndex(readings, point => double.IsFinite(point.MeasuredDb));
            if (strongest >= 0)
            {
                for (int index = strongest + 1; index < readings.Length; index++)
                    if (double.IsFinite(readings[index].MeasuredDb) && readings[index].MeasuredDb > readings[strongest].MeasuredDb)
                        strongest = index;
                selected = strongest;
            }
        }
        gains = values;
        levels = readings;
        suggestions = preview;
        UpdateReadout();
    }

    private void UpdateReadout()
    {
        int index = Active;
        string frequency = FormattableString.Invariant($"{GraphicEq.Frequencies[index]:0.#} Hz");
        string gain = $"增益 {Decibels(gains[index]),5} dB";
        string measurement = "";
        string prediction = "";
        if (levels.Length > 0)
        {
            var point = levels[index];
            measurement = $"实测 {Decibels(point.MeasuredDb),5} dB";
            prediction = $"{(suggestions ? "建议后预测" : "预测")} {Decibels(point.PredictedDb),5} dB";
        }
        Readout = (frequency, measurement, prediction, gain);
        ReadoutChanged?.Invoke(levels.Length > 0
            ? $"{frequency}    {measurement}    {prediction}    {gain}"
            : $"{frequency}    {gain}");
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (Column <= 0 || Bottom <= Top) return;
        var layout = (RenderSize, TableTop, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (layout != labelLayout)
        {
            labels.Clear();
            labelLayout = layout;
        }
        double right = ActualWidth - Right;
        double axis = scrollOffset + Left;
        context.DrawRoundedRectangle(Plot, null, new Rect(RenderSize), 2, 2);
        context.DrawRectangle(Field, null, new Rect(0, TableTop, ActualWidth, ActualHeight - TableTop));
        context.DrawRectangle(Header, null, new Rect(0, TableTop, ActualWidth, RowHeight));
        context.PushClip(new RectangleGeometry(new Rect(axis, 0, Math.Max(0, right - axis), ActualHeight)));
        double activeLeft = Left + Active * Column;
        if (IsEnabled)
        {
            context.DrawRectangle(Selected, null, new Rect(activeLeft, 1, Column, ActualHeight - 2));
            context.DrawRectangle(Amber, null, new Rect(activeLeft, TableTop, Column, RowHeight));
            if (IsKeyboardFocusWithin || hover >= 0)
                context.DrawRectangle(Amber, null, new Rect(Left + selected * Column, 1, Column, 2));
        }
        for (int index = 5; index < GraphicEq.Count; index += 5)
        {
            double edge = GridPixel(Left + index * Column, labelLayout.Dpi);
            context.DrawLine(MinorGrid, new(edge, Top), new(edge, ActualHeight - 1));
        }
        for (double gain = -Limit; gain <= Limit; gain += 3)
        {
            double ordinate = GridPixel(Vertical(gain), labelLayout.Dpi);
            var grid = gain == 0 ? Zero : gain % 6 == 0 ? MajorGrid : MinorGrid;
            context.DrawLine(grid, new(Left, ordinate), new(right, ordinate));
        }
        double zero = Vertical(0);
        for (int index = 0; index < GraphicEq.Count; index++)
        {
            double horizontal = Center(index);
            double ordinate = Vertical(gains[index]);
            context.DrawRoundedRectangle(Slot, index == Active && IsEnabled ? Zero : Track,
                new Rect(horizontal - 2.5, Top - 3, 5, Bottom - Top + 6), 2, 2);
            if (gains[index] != 0)
                context.DrawRectangle(Amber, null, new Rect(horizontal - 1.5, Math.Min(zero, ordinate), 3, Math.Abs(zero - ordinate)));
        }
        if (levels.Length > 0)
        {
            context.PushClip(new RectangleGeometry(new Rect(Left, Top - 1, right - Left, Bottom - Top + 2)));
            DrawCurve(context, levels, Measured, point => point.MeasuredDb, Center, Vertical);
            DrawCurve(context, levels, Predicted, point => point.PredictedDb, Center, Vertical);
            context.Pop();
        }
        for (int index = 0; index < GraphicEq.Count; index++)
        {
            double horizontal = Center(index);
            bool highlighted = index == Active && IsEnabled;
            DrawHandle(context, horizontal, Vertical(gains[index]), highlighted);
            Label(context, FrequencyLabel(GraphicEq.Frequencies[index]), horizontal, TableTop + RowHeight / 2, highlighted ? Slot : Text);
            if (levels.Length > 0)
            {
                var reading = levels[index];
                DrawReading(context, horizontal, 1, reading.MeasuredDb, Measured.Brush);
                DrawReading(context, horizontal, 2, reading.PredictedDb, Predicted.Brush);
            }
            Label(context, Decibels(gains[index]), horizontal, ActualHeight - RowHeight / 2,
                gains[index] != 0 || highlighted ? Amber : Dim);
        }
        context.Pop();
        context.PushTransform(new TranslateTransform(scrollOffset, 0));
        DrawScale(context);
        context.Pop();
        context.DrawRoundedRectangle(null, Frame, new Rect(scrollOffset + 0.5, 0.5, ActualWidth - scrollOffset - 1, ActualHeight - 1), 2, 2);
    }

    private void DrawScale(DrawingContext context)
    {
        double axis = GridPixel(Left, labelLayout.Dpi);
        double top = GridPixel(TableTop, labelLayout.Dpi);
        double separator = GridPixel(ActualHeight - RowHeight, labelLayout.Dpi);
        context.DrawLine(Frame, new(axis, top), new(axis, ActualHeight - 1));
        context.DrawLine(Frame, new(0, top), new(ActualWidth - scrollOffset, top));
        context.DrawLine(MajorGrid, new(0, separator), new(ActualWidth - scrollOffset, separator));
        for (double gain = -Limit; gain <= Limit; gain += 6)
        {
            double ordinate = GridPixel(Vertical(gain), labelLayout.Dpi);
            context.DrawLine(gain == 0 ? Zero : MajorGrid, new(axis - 7, ordinate), new(axis, ordinate));
            Label(context, gain == 0 ? "0 dB" : gain.ToString("+0;-0", CultureInfo.InvariantCulture),
                axis - 28, ordinate, gain == 0 ? Text : Dim);
        }
        Label(context, "Hz", axis - 20, TableTop + RowHeight / 2, Text);
        if (levels.Length > 0)
        {
            double measuredRow = TableTop + 1.5 * RowHeight;
            double predictedRow = TableTop + 2.5 * RowHeight;
            context.DrawLine(Measured, new(axis - 56, measuredRow), new(axis - 36, measuredRow));
            context.DrawLine(Predicted, new(axis - 56, predictedRow), new(axis - 36, predictedRow));
            Label(context, "实测", axis - 20, measuredRow, Measured.Brush);
            Label(context, "预测", axis - 20, predictedRow, Predicted.Brush);
        }
        double gainRow = ActualHeight - RowHeight / 2;
        DrawHandle(context, axis - 46, gainRow, false);
        Label(context, "增益", axis - 20, gainRow, Amber);
    }

    private static void DrawHandle(DrawingContext context, double horizontal, double ordinate, bool highlighted)
    {
        double halfWidth = highlighted ? 9 : 7;
        double halfHeight = highlighted ? 5 : 4;
        if (highlighted)
            context.DrawRoundedRectangle(Slot, Highlight, new Rect(horizontal - 11, ordinate - 7, 22, 14), 2, 2);
        context.DrawRoundedRectangle(Amber, HandleEdge,
            new Rect(horizontal - halfWidth, ordinate - halfHeight, halfWidth * 2, halfHeight * 2), 2, 2);
        double inset = halfWidth - 2;
        double shine = ordinate - halfHeight + 1.5;
        context.DrawLine(HandleLight, new(horizontal - inset, shine), new(horizontal + inset, shine));
        context.DrawLine(HandleMark, new(horizontal - inset, ordinate), new(horizontal + inset, ordinate));
    }

    private void DrawReading(DrawingContext context, double horizontal, int row, double db, Brush brush)
    {
        bool valid = double.IsFinite(db);
        Label(context, Decibels(db), horizontal, TableTop + (row + 0.5) * RowHeight, valid ? brush : Dim);
        if (!valid || Math.Abs(db) <= Limit) return;
        double center = horizontal + (row == 1 ? -6 : 6);
        double tip = db > 0 ? Top - 12 : Bottom + 12;
        double edge = db > 0 ? Top - 7 : Bottom + 7;
        var triangle = new StreamGeometry();
        using (var shape = triangle.Open())
        {
            shape.BeginFigure(new(center, tip), true, true);
            shape.LineTo(new(center - 3.5, edge), true, false);
            shape.LineTo(new(center + 3.5, edge), true, false);
        }
        context.DrawGeometry(brush, null, triangle);
    }

    private void Label(DrawingContext context, string value, double horizontal, double vertical, Brush brush)
    {
        var center = new Point(horizontal, vertical);
        if (labels.TryGetValue(center, out var cached) && cached.Value == value && cached.Ink == brush)
        {
            context.DrawDrawing(cached.Drawing);
            return;
        }
        const double size = 11.5;
        var label = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Digits,
            size, brush, labelLayout.Dpi);
        if (label.Width > Column - 2) label.SetFontSize(size * (Column - 2) / label.Width);
        var drawing = new DrawingGroup();
        using (var content = drawing.Open())
            content.DrawText(label, TextOrigin(label, horizontal, vertical));
        drawing.Freeze();
        labels[center] = (value, brush, drawing);
        context.DrawDrawing(drawing);
    }

    internal void SetBand(int index, double db)
    {
        if (!IsEnabled || !double.IsFinite(db) || (uint)index >= GraphicEq.Count) return;
        double value = Math.Round(Math.Clamp(db, -Limit, Limit), 1);
        if (gains[index] == value) return;
        var next = gains.ToArray();
        next[index] = value;
        Edited?.Invoke(next);
    }

    private int HitColumn(double horizontal) => horizontal < scrollOffset + Left || horizontal > ActualWidth - Right
        ? -1 : Math.Clamp((int)((horizontal - Left) / Column), 0, GraphicEq.Count - 1);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        var position = args.GetPosition(this);
        int index = HitColumn(position.X);
        if (index < 0) return;
        Focus();
        selected = hover = index;
        UpdateReadout();
        args.Handled = true;
        if (args.ClickCount == 2)
        {
            SetBand(selected, 0);
            return;
        }
        if (position.Y > Bottom + 8) return;
        dragStart = gains[selected];
        dragOffset = position.Y - Vertical(dragStart);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        var position = args.GetPosition(this);
        if (IsMouseCaptured)
        {
            if (args.LeftButton == MouseButtonState.Released) ReleaseMouseCapture();
            else SetBand(selected, Limit - (position.Y - dragOffset - Top) * (2 * Limit) / (Bottom - Top));
            return;
        }
        int index = HitColumn(position.X);
        Cursor = position.Y <= Bottom + 8 && index >= 0 ? Cursors.SizeNS : Cursors.Arrow;
        if (hover == index) return;
        hover = index;
        UpdateReadout();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        args.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs args)
    {
        hover = -1;
        UpdateReadout();
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs args)
    {
        base.OnIsKeyboardFocusedChanged(args);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        if (IsMouseCaptured && args.Key != Key.Escape) return;
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 0.1;
        switch (args.Key)
        {
            case Key.Escape when IsMouseCaptured:
                SetBand(selected, dragStart);
                ReleaseMouseCapture();
                break;
            case Key.Left: selected = Math.Max(0, selected - 1); break;
            case Key.Right: selected = Math.Min(GraphicEq.Count - 1, selected + 1); break;
            case Key.Up: SetBand(selected, gains[selected] + step); break;
            case Key.Down: SetBand(selected, gains[selected] - step); break;
            case Key.Home: SetBand(selected, 0); break;
            default: return;
        }
        hover = -1;
        args.Handled = true;
        BringIntoView(new Rect(selected * Column, 0, Left + Column, ActualHeight));
        UpdateReadout();
    }
}
