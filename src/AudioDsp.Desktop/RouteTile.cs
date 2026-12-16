using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioDsp.Desktop;

public sealed class PeakMeter : FrameworkElement
{
    private static readonly Brush Track = ResponsePlot.MakeBrush("#333D4B");
    private static readonly Brush Red = ResponsePlot.MakeBrush("#FF797E");
    private static readonly Brush Yellow = ResponsePlot.MakeBrush("#F6BC78");
    internal Brush Fill { get; init; } = ResponsePlot.ColorFor(0);
    internal double RangeDb { get; init; } = 60;
    private double level;

    internal void Reset()
    {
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

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRoundedRectangle(Track, null, new Rect(RenderSize), 2, 2);
        context.DrawRoundedRectangle(level >= 1 ? Red : level >= 0.93 ? Yellow : Fill,
            null, new Rect(0, 0, ActualWidth * level, ActualHeight), 2, 2);
    }
}

internal sealed class RouteTile : Border
{
    private readonly TextBlock name = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock detail = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock gain = new() { FontSize = 12 };
    private readonly CheckBox enabled = new() { VerticalAlignment = VerticalAlignment.Center, ToolTip = "启用或停用此输出" };
    private readonly TextBlock state = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly PeakMeter meter;
    private readonly Brush color;
    private readonly Brush normal = ResponsePlot.MakeBrush("#9EABBF");
    private readonly Brush warn = ResponsePlot.MakeBrush("#FFB580");
    private readonly Brush selectedBackground = ResponsePlot.MakeBrush("#232D36");
    private readonly Brush background = ResponsePlot.MakeBrush("#141920");
    private readonly Brush line = ResponsePlot.MakeBrush("#2B333F");
    private OutputSettings route;
    private bool offline;

    internal RouteTile(OutputSettings output, int index, Action select, Action<bool> toggle)
    {
        route = output;
        color = ResponsePlot.ColorFor(index);
        meter = new PeakMeter { Fill = color, Height = 4, Margin = new Thickness(0, 8, 0, 0) };
        CornerRadius = new CornerRadius(7);
        BorderThickness = new Thickness(1);
        Margin = new Thickness(0, 0, 0, 7);
        Padding = new Thickness(11, 10, 11, 10);
        Cursor = Cursors.Hand;
        var container = new DockPanel();
        DockPanel.SetDock(meter, Dock.Bottom);
        container.Children.Add(meter);
        enabled.Click += (_, _) => toggle(enabled.IsChecked == true);
        container.Children.Add(enabled);
        var right = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(right, Dock.Right);
        gain.Foreground = color;
        right.Children.Add(gain);
        right.Children.Add(state);
        container.Children.Add(right);
        var center = new StackPanel { Margin = new Thickness(2, 0, 0, 0) };
        detail.Foreground = normal;
        detail.Margin = new Thickness(0, 3, 0, 0);
        center.Children.Add(name);
        center.Children.Add(detail);
        container.Children.Add(center);
        Child = container;
        MouseLeftButtonDown += (_, _) => select();
    }

    internal void Update(OutputSettings output, bool selected, DeviceInfo? device)
    {
        route = output;
        offline = device == null;
        enabled.IsChecked = route.Enabled;
        name.Text = route.Name;
        name.Foreground = color;
        detail.Text = device == null ? (route.DeviceName.Length == 0 ? "请选择物理设备" : route.DeviceName)
            : device.IsUsb ? $"USB  ·  {device.Name}" : device.Name;
        gain.Text = $"{route.GainDb:+0.0;-0.0;0.0} dB";
        Background = selected ? selectedBackground : background;
        BorderBrush = selected ? color : line;
        Opacity = route.Enabled ? 1 : 0.7;
        ShowStatus(null);
    }

    internal void ShowStatus(RouteStatus? status)
    {
        meter.SetPeak(status?.Peak ?? 0);
        string label = !route.Enabled ? "已停用" : offline ? "离线" : route.Muted ? "静音" :
            status?.Clipped == true ? "削波" : status?.Active == false ? "等待" :
            route.Solo ? "独听" : $"{route.DelayMs:0.00} ms";
        if (state.Text != label)
            state.Text = label;
        state.Foreground = offline || route.Muted || status?.Clipped == true || status?.Active == false ? warn : normal;
        ToolTip = status == null ? detail.Text : $"{detail.Text} · {status.Message}";
    }
}
