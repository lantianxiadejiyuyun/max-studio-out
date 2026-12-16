using AudioDsp.Audio;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AudioDsp.Desktop;

public partial class DeviceVolumeControl : UserControl
{
    private readonly Func<string, IPlaybackVolume> open;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer write = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private IPlaybackVolume? endpoint;
    private string? deviceId;
    private bool updating;

    public DeviceVolumeControl() : this(DeviceVolume.OpenPlayback) { }

    internal DeviceVolumeControl(Func<string, IPlaybackVolume> open)
    {
        this.open = open;
        InitializeComponent();
        IsEnabled = false;
        refresh.Tick += (_, _) => RefreshLevel();
        write.Tick += (_, _) => Flush();
        Level.ValueChanged += (_, _) =>
        {
            if (updating || endpoint == null || !IsEnabled) return;
            ShowPercent((int)Level.Value, MuteDevice.IsChecked == true);
            if (!write.IsEnabled) write.Start();
        };
        Level.LostMouseCapture += (_, _) => Flush();
        MuteDevice.Click += (_, _) =>
        {
            bool muted = MuteDevice.IsChecked == true;
            Flush();
            Change(device => device.SetMuted(muted));
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Connect();
            else Disconnect();
        };
        Unloaded += (_, _) => Disconnect();
    }

    internal void BindDevice(string? id)
    {
        if (deviceId == id && endpoint != null) return;
        Disconnect();
        deviceId = id;
        if (IsVisible) Connect();
    }

    private void Connect()
    {
        if (deviceId == null) return;
        RefreshLevel();
        refresh.Start();
    }

    private void Disconnect()
    {
        refresh.Stop();
        Flush();
        Clear("请先选择在线的物理输出设备。");
    }

    private void Clear(string message)
    {
        write.Stop();
        var old = endpoint;
        endpoint = null;
        IsEnabled = false;
        Level.Value = 0;
        Percent.Text = "不可用";
        Percent.Foreground = (Brush)FindResource("Dim");
        MuteDevice.IsChecked = false;
        MuteDevice.Content = "设备静音";
        ToolTip = message;
        try { old?.Dispose(); }
        catch (Exception error) { SettingsStore.Log(error.Message); }
    }

    private void ShowPercent(int value, bool muted)
    {
        Percent.Text = $"{value}%";
        Percent.Foreground = (Brush)FindResource(muted || value == 0 ? "Amber" : "Accent");
    }

    private void RefreshLevel()
    {
        if (deviceId == null || write.IsEnabled || Level.IsMouseCaptureWithin) return;
        try
        {
            endpoint ??= open(deviceId);
            var state = endpoint.Read();
            updating = true;
            Level.Value = state.Percent;
            MuteDevice.IsChecked = state.Muted;
            MuteDevice.Content = state.Muted ? "设备已静音" : "设备静音";
            ShowPercent(state.Percent, state.Muted);
            ToolTip = "直接调节 Windows 设备音量，影响使用这台设备的所有应用。";
            IsEnabled = true;
        }
        catch (Exception error) { Clear(error.Message); }
        finally { updating = false; }
    }

    private void Flush()
    {
        if (!write.IsEnabled) return;
        write.Stop();
        int value = (int)Level.Value;
        Change(device => device.SetPercent(value));
    }

    private void Change(Action<IPlaybackVolume> apply)
    {
        if (endpoint == null) return;
        try
        {
            apply(endpoint);
            RefreshLevel();
        }
        catch (Exception error)
        {
            SettingsStore.Log($"设备音量设置失败 · {error.Message}");
            Clear($"设备音量设置失败 · {error.Message}");
        }
    }
}
