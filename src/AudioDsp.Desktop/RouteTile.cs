using AudioDsp.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioDsp.Desktop;

public sealed class PeakMeter : FrameworkElement
{
    private static readonly Brush Track = ResponsePlot.MakeBrush("#384757");
    private static readonly Brush Tick = ResponsePlot.MakeBrush("#A6B5C6");
    private static readonly Brush Red = ResponsePlot.MakeBrush("#FF777D");
    private static readonly Brush Yellow = ResponsePlot.MakeBrush("#FFB65C");
    private static readonly Typeface Font = new("Consolas");
    internal Brush Fill { get; init; } = ResponsePlot.ColorFor(0);
    internal double RangeDb { get; init; } = 60;
    public bool ShowScale { get; set; }
    private double level;
    private DrawingGroup? scale;
    private (Size Size, double Dpi) scaleLayout;

    internal static string Reading(double? peak) => peak switch
    {
        null => "— dBFS",
        <= 0 => "−∞ dBFS",
        _ => $"{20 * Math.Log10(peak.Value):0.0} dBFS"
    };

    internal void Reset()
    {
        if (level == 0) return;
        level = 0;
        InvalidateVisual();
    }

    internal void SetPeak(double peak)
    {
        double target = Math.Clamp(1 + 20 * Math.Log10(Math.Max(peak, 0.000001)) / RangeDb, 0, 1);
        double value = Math.Max(level - 0.07, target);
        if (value == level) return;
        level = value;
        InvalidateVisual();
    }

    private DrawingGroup DrawScale(double dpi)
    {
        var result = new DrawingGroup();
        using var context = result.Open();
        foreach (int db in new[] { -60, -48, -36, -24, -12, -6, 0 })
        {
            if (db == -6 && ActualWidth < 235) continue;
            var text = new FormattedText(db.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, Font, 11, Tick, dpi);
            double horizontal = Math.Clamp(ActualWidth * (1 + db / RangeDb) - text.Width / 2, 0, ActualWidth - text.Width);
            context.DrawText(text, new Point(horizontal, ActualHeight - text.Height));
        }
        return result;
    }

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth < 2 || ActualHeight < 1) return;
        double height = ShowScale ? Math.Max(1, ActualHeight - 17) : ActualHeight;
        int segments = Math.Max(1, (int)(ActualWidth / 6));
        for (int index = 0; index < segments; index++)
        {
            double left = Math.Round(index * ActualWidth / segments);
            double right = Math.Round((index + 1) * ActualWidth / segments);
            double position = (double)index / segments;
            double db = (position - 1) * RangeDb;
            Brush brush = position >= level ? Track : index == segments - 1 ? Red : db >= -6 ? Yellow : Fill;
            context.DrawRectangle(brush, null, new Rect(left, 0, right - left - 1, height));
        }
        if (!ShowScale || ActualWidth < 130) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (scale == null || scaleLayout != (RenderSize, dpi))
        {
            scaleLayout = (RenderSize, dpi);
            scale = DrawScale(dpi);
        }
        context.DrawDrawing(scale);
    }
}

internal sealed class RouteTile : Border
{
    private readonly TextBlock name = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock detail = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly CheckBox enabled = new() { VerticalAlignment = VerticalAlignment.Center, ToolTip = "启用或停用此输出" };
    private readonly TextBlock gain;
    private readonly TextBlock delay;
    private readonly TextBlock peak;
    private readonly TextBlock state = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly PeakMeter meter;
    private readonly Brush color;
    private readonly Brush normal;
    private readonly Brush warn;
    private readonly Brush danger;
    private readonly Border stripe = new() { Width = 3 };
    private readonly Brush selectedBackground;
    private OutputSettings route;
    private bool offline;
    private string filter = "";
    private RouteStatus? previous;

    internal RouteTile(OutputSettings output, int index, Action select, Action<bool> toggle)
    {
        route = output;
        color = ResponsePlot.ColorFor(index);
        normal = (Brush)FindResource("Dim");
        warn = (Brush)FindResource("Amber");
        danger = (Brush)FindResource("Red");
        var tint = ((SolidColorBrush)color).Color;
        selectedBackground = new SolidColorBrush(Color.FromArgb(32, tint.R, tint.G, tint.B));
        BorderThickness = new Thickness(0, 0, 0, 1);
        BorderBrush = (Brush)FindResource("Line");
        Cursor = Cursors.Hand;
        Focusable = true;
        var container = new DockPanel();
        container.Children.Add(stripe);
        var rows = new StackPanel { Margin = new Thickness(10, 9, 11, 9) };
        container.Children.Add(rows);
        Child = container;

        TextBlock Column(DockPanel parent, string description)
        {
            var text = new TextBlock
            {
                Style = (Style)FindResource("Readout"), TextAlignment = TextAlignment.Right, Width = 82, ToolTip = description
            };
            DockPanel.SetDock(text, Dock.Right);
            parent.Children.Add(text);
            return text;
        }
        var first = new DockPanel { Height = 20 };
        gain = Column(first, "软件增益");
        gain.Foreground = color;
        enabled.Click += (_, _) => toggle(enabled.IsChecked == true);
        first.Children.Add(enabled);
        DockPanel.SetDock(state, Dock.Right);
        first.Children.Add(state);
        name.VerticalAlignment = VerticalAlignment.Center;
        first.Children.Add(name);
        rows.Children.Add(first);

        var second = new DockPanel { Height = 22 };
        delay = Column(second, "延迟补偿");
        detail.Foreground = normal;
        detail.VerticalAlignment = VerticalAlignment.Center;
        second.Children.Add(detail);
        rows.Children.Add(second);

        var last = new DockPanel { Height = 18, Margin = new Thickness(0, 2, 0, 0) };
        peak = Column(last, "输出峰值");
        peak.FontSize = 12;
        meter = new PeakMeter { Fill = color, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        last.Children.Add(meter);
        rows.Children.Add(last);
        MouseLeftButtonDown += (_, _) => { Focus(); select(); };
        KeyDown += (_, args) =>
        {
            if (!IsKeyboardFocused || args.Key is not (Key.Enter or Key.Space)) return;
            select();
            args.Handled = true;
        };
    }

    internal void Update(OutputSettings output, bool selected, DeviceInfo? device)
    {
        route = output;
        offline = device == null;
        enabled.IsChecked = route.Enabled;
        AutomationProperties.SetName(enabled, $"启用{route.Name}");
        name.Text = route.Name;
        name.Foreground = selected ? color : (Brush)FindResource("Text");
        detail.Text = device == null ? (route.DeviceName.Length == 0 ? "请选择物理设备" : route.DeviceName)
            : device.IsUsb ? $"USB  ·  {device.Name}" : device.Name;
        gain.Text = $"{route.GainDb:+0.0;-0.0;0.0} dB";
        delay.Text = $"{route.DelayMs:0.00} ms";
        filter = (route.HighPass.Enabled, route.LowPass.Enabled) switch
        {
            (true, true) => "带通",
            (true, false) => $"高通 {route.HighPass.Frequency:0} Hz",
            (false, true) => $"低通 {route.LowPass.Frequency:0} Hz",
            _ => "全频"
        };
        stripe.Background = color;
        stripe.Opacity = selected ? 1 : 0.5;
        Background = selected ? selectedBackground : Brushes.Transparent;
        Opacity = route.Enabled ? 1 : 0.65;
        ShowStatus(previous);
    }

    internal void ShowStatus(RouteStatus? status)
    {
        previous = status;
        bool live = route.Enabled && !offline && status?.Active == true;
        if (live) meter.SetPeak(status!.Peak);
        else meter.Reset();
        string label = !route.Enabled ? "已停用" : offline ? "离线" : route.Muted ? "静音" :
            status?.Clipped == true ? "削波保护" : status?.Active == false ? "等待" :
            route.Solo ? "独听" : filter;
        state.Text = label;
        state.Foreground = route.Muted || status?.Clipped == true ? danger :
            offline || status?.Active == false || route.Solo ? warn : normal;
        peak.Text = PeakMeter.Reading(live ? status!.Peak : null);
        peak.Foreground = status?.Clipped == true ? danger : live ? color : normal;
        ToolTip = status == null ? detail.Text : $"{detail.Text} · {status.Message}";
    }
}
