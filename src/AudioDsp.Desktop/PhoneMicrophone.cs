using AudioDsp.Core;
using AudioDsp.Phone;
using System.Windows;
using System.Windows.Controls;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private PhoneSession RequirePhone() => phone.Connected ??
        throw new InvalidOperationException("手机麦克风未连接，请回到手机页面恢复连接或重新扫码。");

    private void RefreshAvailable()
    {
        if (systemDevices == null || closing) return;
        devices = phoneDevice == null ? systemDevices : [phoneDevice, .. systemDevices];
        if (!ready) InitializeSession();
        else Rebuild();
        DevicesChanged?.Invoke();
    }

    private void PhoneChanged(float? peak)
    {
        if (closing) return;
        var connected = phone.Connected;
        PhoneButton.Content = connected != null ? "手机已连接" : phone.Reconnecting ? "等待重连" :
            phone.Waiting ? "等待扫码" : "手机麦克风";
        PhoneButton.Foreground = BrushFor(connected != null ? "Accent" : phone.Reconnecting ? "Amber" : "Text");
        if (connected != null && phoneDevice?.SampleRate == connected.SampleRate) return;
        if (connected == null && phoneDevice == null) return;
        phoneDevice = connected == null ? null : new DeviceInfo(Routing.PhoneId, "手机麦克风", true, connected.SampleRate, 1, false);
        RefreshAvailable();
    }

    private async Task StopPhoneOutput()
    {
        running = false;
        busy = true;
        Run.IsEnabled = false;
        RunState.Text = "停止中";
        try { await StopAfterFailure(); }
        finally
        {
            busy = false;
            Run.IsEnabled = true;
            if (!closing)
            {
                Rebuild();
                Notify("手机音频已中断，输出已停止。恢复连接后请手动开始输出。", true);
            }
        }
    }

    private void OpenPhone(object sender, RoutedEventArgs args) => ShowPhone(this);

    private bool ShowPhone(Window owner)
    {
        if (busy || closing || phone.Parent != null) return false;
        var dialog = new ToolWindow(owner, "手机麦克风", 636);
        dialog.Note("连接一次即可在音源、试听、扫频和一键校准中选择。关闭此窗口或切换音源会保留连接。");
        phone.Margin = new Thickness(0, 14, 0, 0);
        phone.Visibility = Visibility.Visible;
        dialog.Body.Children.Add(phone);
        var row = new DockPanel { Margin = new Thickness(0, 15, 0, 0) };
        row.Children.Add(Caption("输入峰值"));
        var reading = EditorReadout("等待连接");
        reading.MinWidth = 100;
        reading.TextAlignment = TextAlignment.Right;
        DockPanel.SetDock(reading, Dock.Right);
        row.Children.Add(reading);
        var meter = new PeakMeter { Height = 9, RangeDb = 90, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(meter);
        dialog.Body.Children.Add(row);
        dialog.Note("待机只发送电平。开始测量或选择手机作为音源并开始输出后才传输音频。手机可随时停止。");
        dialog.ActionButton("关闭", (_, _) => dialog.Close());
        bool asInput = owner == this;
        var use = dialog.ActionButton(asInput ? "设为输入音源" : "用手机测量", (_, _) =>
        {
            if (phone.Connected == null) return;
            if (asInput)
            {
                if (running || busy) return;
                Source.SelectedItem = Source.Items.Cast<Choice>().First(choice => choice.Id == Routing.PhoneId);
            }
            dialog.DialogResult = true;
        }, true);
        if (asInput && running) use.ToolTip = "请先停止输出，或稍后在输入音源列表中选择手机。";
        void Refresh(float? peak)
        {
            use.IsEnabled = !busy && !running && !phone.Switching && phoneDevice != null && phone.Connected != null;
            if (peak.HasValue) meter.SetPeak(peak.Value);
            else meter.Reset();
            reading.Text = peak == null ? "等待连接" : peak < 0.000001f ? "无信号" : $"{20 * Math.Log10(peak.Value):F1} dBFS";
        }
        phone.Changed += Refresh;
        Refresh(phone.Connected?.Status.Peak);
        try { return dialog.ShowDialog() == true; }
        finally
        {
            phone.Changed -= Refresh;
            dialog.Body.Children.Remove(phone);
        }
    }
}
