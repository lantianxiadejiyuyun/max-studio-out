using AudioDsp.Phone;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AudioDsp.Desktop;

internal sealed class PhonePanel : StackPanel
{
    private readonly ComboBox network = new() { DisplayMemberPath = nameof(NetworkAddress.Name) };
    private readonly Button connect = new() { Content = "生成二维码", MinWidth = 108, Margin = new Thickness(7, 0, 0, 0) };
    private readonly Image qr = new() { Width = 184, Height = 184, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 16, 0) };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
    private readonly TextBlock code = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 0, 0) };
    private readonly TextBlock identity = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0) };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private PhoneSession? session;
    private CancellationTokenSource? opening;
    private bool switching;
    internal event Action<float?>? Changed;
    internal PhoneSession? Connected => session?.Status.Connected == true ? session : null;
    internal bool Switching => switching;
    internal bool Reconnecting => session?.Reconnecting == true;
    internal bool Waiting => session != null && !Reconnecting && Connected == null;

    internal PhonePanel()
    {
        var bar = new DockPanel();
        DockPanel.SetDock(connect, Dock.Right);
        bar.Children.Add(connect);
        bar.Children.Add(network);
        Children.Add(bar);
        var details = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        details.Children.Add(qr);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        code.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        code.SetResourceReference(TextBlock.FontFamilyProperty, "Digits");
        identity.SetResourceReference(TextBlock.FontFamilyProperty, "Digits");
        identity.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        text.Children.Add(hint);
        text.Children.Add(code);
        text.Children.Add(identity);
        details.Children.Add(text);
        Children.Add(details);
        timer.Tick += (_, _) => Refresh();
        connect.Click += async (_, _) =>
        {
            if (session != null) await DisconnectAsync();
            else await OpenAsync();
        };
        Reset();
    }

    private void Reset()
    {
        qr.Source = null;
        qr.Visibility = identity.Visibility = code.Visibility = Visibility.Collapsed;
        identity.Text = code.Text = "";
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        var last = (network.SelectedItem as NetworkAddress)?.Address;
        network.IsEnabled = true;
        try
        {
            var addresses = PhoneSession.Addresses();
            network.ItemsSource = addresses;
            network.SelectedItem = addresses.FirstOrDefault(item => item.Address.Equals(last)) ?? addresses.FirstOrDefault();
            hint.Text = addresses.Length > 0 ? "手机和电脑连接同一局域网，选择电脑地址后生成二维码。关闭窗口后仍可继续配对。" :
                "未找到局域网 IPv4 地址。联网后点击刷新，或改用电脑麦克风。";
        }
        catch (Exception error) { hint.Text = $"无法读取网卡 · {error.Message}"; }
        connect.Content = network.SelectedItem == null ? "刷新网卡" : "生成二维码";
    }

    private async Task OpenAsync()
    {
        if (switching) return;
        if (network.SelectedItem is not NetworkAddress adapter) { Reset(); return; }
        switching = true;
        connect.IsEnabled = network.IsEnabled = false;
        hint.Text = "正在创建本机 HTTPS 连接…";
        using var request = new CancellationTokenSource();
        opening = request;
        Changed?.Invoke(null);
        try
        {
            var server = await Task.Run(() => PhoneSession.StartAsync(adapter.Address, request.Token));
            if (request.IsCancellationRequested) { await server.DisposeAsync(); return; }
            session = server;
            using var image = new MemoryStream(server.CreateQrPng());
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = image;
            bitmap.EndInit();
            bitmap.Freeze();
            qr.Source = bitmap;
            qr.Visibility = identity.Visibility = code.Visibility = Visibility.Visible;
            hint.Text = "系统相机扫码后，在浏览器中允许麦克风。10 分钟内可配对一台手机。若扫码丢失密钥，请在手机页面输入下方配对码。\n" +
                (server.TemporaryCertificate ? "临时证书请核对地址和指纹。无法核对时请换用受信证书。" :
                    "正在使用指定的服务器证书，请核对地址。");
            code.Text = $"配对码   {server.PairingCode}";
            identity.Text = $"{server.Address}\nSHA-256  {server.Fingerprint}";
            connect.Content = "关闭连接";
            timer.Start();
        }
        catch (Exception error)
        {
            if (session != null) await session.DisposeAsync();
            session = null;
            Reset();
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Amber");
            hint.Text = error is OperationCanceledException ? "已停止连接。" : $"手机连接启动失败 · {error.Message}";
        }
        finally
        {
            switching = false;
            opening = null;
            connect.IsEnabled = true;
            Changed?.Invoke(null);
        }
    }

    private void Refresh()
    {
        if (session == null) return;
        var state = session.Status;
        if (state.Ended)
        {
            _ = DisconnectAsync(state.SampleRate == 0 ? "二维码已过期，请重新生成。" : "手机已断开。再次连接请重新生成二维码。");
            return;
        }
        if (!state.Connected && !session.Reconnecting) return;
        qr.Source = null;
        qr.Visibility = identity.Visibility = code.Visibility = Visibility.Collapsed;
        identity.Text = code.Text = "";
        connect.Content = "断开手机";
        if (!state.Connected)
        {
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Amber");
            hint.Text = "等待手机恢复。请在 90 秒内返回原浏览器标签页，按提示重新授权。换手机请先断开。";
            Changed?.Invoke(null);
            return;
        }
        hint.SetResourceReference(TextBlock.ForegroundProperty, state.Processing == 0 ? "Accent" : "Amber");
        string effects = state.Processing switch
        {
            0 => "浏览器报告已关闭自动音频处理",
            1 => "手机仍启用自动音频处理，可能影响音量和 EQ",
            _ => "无法确认自动音频处理状态，音量和 EQ 仅供参考"
        };
        hint.Text = $"手机已连接  ·  {state.SampleRate} Hz  ·  {effects}。请保持手机页面在前台。";
        Changed?.Invoke(state.Peak);
    }

    internal void Shutdown()
    {
        timer.Stop();
        opening?.Cancel();
        var previous = session;
        session = null;
        if (previous == null) return;
        try { previous.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch (Exception error) { SettingsStore.Log($"关闭手机连接时出错 · {error.Message}"); }
    }

    internal async Task DisconnectAsync(string? message = null)
    {
        opening?.Cancel();
        timer.Stop();
        var previous = session;
        session = null;
        if (previous == null) return;
        switching = true;
        connect.IsEnabled = false;
        Changed?.Invoke(null);
        try { await previous.DisposeAsync(); }
        catch (Exception error) { message = $"关闭手机连接时出错 · {error.Message}"; }
        finally
        {
            Reset();
            if (message != null) hint.Text = message;
            switching = false;
            connect.IsEnabled = true;
            Changed?.Invoke(null);
        }
    }
}
