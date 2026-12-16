using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private OutputSettings[] ConnectedOutputs() => settings.Outputs.Where(route => Available.Any(device =>
            device.Id == route.DeviceId && Routing.CanOutput(settings, device)))
        .OrderByDescending(route => route.Enabled).DistinctBy(route => route.DeviceId).ToArray();

    private void OpenDeviceVolumes(object sender, RoutedEventArgs args) => ShowDeviceVolumes(this);

    private void ShowDeviceVolumes(Window owner)
    {
        var dialog = new ToolWindow(owner, "Windows 设备音量", 560);
        dialog.Note("拖动即调整 Windows 设备音量，影响该设备上的所有应用，保留静音状态。", "Amber");
        var list = new StackPanel();
        dialog.Body.Children.Add(list);
        dialog.Note("设备音量由 Windows 保存。主音量、通道增益和通道静音只影响 AudioDSP 播放。");
        var labels = new List<(OutputSettings Route, TextBlock Label)>();
        void ShowLevels()
        {
            var master = Routing.Master(settings, TrackedVolume);
            foreach (var (route, label) in labels)
            {
                string software = !route.Enabled ? "已停用" : route.Muted || master.Muted ? "软件已静音" :
                    !route.Solo && settings.Outputs.Any(other => other.Enabled && other.Solo) ? "其他通道独听中" :
                    $"主音量与通道增益合计 {master.Db + route.GainDb:+0.0;-0.0;0.0} dB";
                label.Text = $"AudioDSP  ·  {software}";
            }
        }
        void Refresh()
        {
            labels.Clear();
            list.Children.Clear();
            foreach (var route in ConnectedOutputs())
            {
                var device = Available.First(item => item.Id == route.DeviceId);
                list.Children.Add(new TextBlock
                {
                    Text = $"{route.Name}  ·  {device.Name}", TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 16, 0, 4), FontWeight = FontWeights.SemiBold
                });
                var control = new DeviceVolumeControl();
                control.BindDevice(device.Id);
                list.Children.Add(control);
                var label = Caption("");
                labels.Add((route, label));
                list.Children.Add(label);
            }
            ShowLevels();
            if (list.Children.Count == 0) list.Children.Add(Caption("没有已连接的物理输出设备。"));
        }
        dialog.ActionButton("系统声音设置", (_, _) => OpenTarget(dialog, "ms-settings:sound"));
        dialog.ActionButton("重新扫描", (_, _) => host.RequestRefresh());
        dialog.ActionButton("关闭", (_, _) => dialog.Close(), true);
        Refresh();
        DevicesChanged += Refresh;
        MasterLevelChanged += ShowLevels;
        try { dialog.ShowDialog(); }
        finally
        {
            DevicesChanged -= Refresh;
            MasterLevelChanged -= ShowLevels;
        }
    }
}
