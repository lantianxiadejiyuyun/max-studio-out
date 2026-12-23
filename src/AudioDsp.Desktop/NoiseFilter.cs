using AudioDsp.Audio;
using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private bool NoiseRateChanged => settings.Noise is { } noise && CurrentSource is { SampleRate: > 0 } source &&
        EngineSettings.StreamRate(source.SampleRate) != noise.Profile.SampleRate;

    private void UpdateNoiseButton()
    {
        bool enabled = settings.Noise?.Enabled == true;
        bool mismatch = NoiseRateChanged;
        NoiseFilter.Foreground = BrushFor(mismatch ? "Amber" : enabled ? "Accent" : "Text");
        NoiseFilter.Content = mismatch ? "底噪需重采" : enabled ? $"降噪 {settings.Noise!.ReductionDb} dB" : "底噪过滤";
        NoiseFilter.ToolTip = mismatch ? "采样率已变化，当前直通。请重新采集底噪。" :
            "从当前输入学习底噪，在分发到所有音箱之前过滤。";
    }

    private void OpenNoiseFilter(object sender, RoutedEventArgs args)
    {
        if (!ready || busy || closing) return;
        var original = settings.Noise;
        bool fromPhone = settings.InputId == Routing.PhoneId;
        var dialog = new ToolWindow(this, "底噪过滤", 566);
        dialog.Note($"当前音源  ·  {settings.InputName}", "Accent");
        dialog.Note("让输入连续 3 秒只保留底噪，避开音乐和说话声。虚拟声卡可播放一段只有底噪的录音。采集成功后自动启用。");
        var card = new StackPanel();
        dialog.Body.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"), Margin = new Thickness(0, 12, 0, 0), Child = card
        });
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        card.Children.Add(summary);
        var progress = new ProgressBar
        {
            Height = 5, Margin = new Thickness(0, 12, 0, 0), Maximum = 1, BorderThickness = new Thickness(0),
            Background = BrushFor("Raised"), Foreground = BrushFor("Accent")
        };
        card.Children.Add(progress);
        var toggle = new CheckBox { Content = "启用底噪过滤", Margin = new Thickness(0, 14, 0, 0) };
        card.Children.Add(toggle);
        var row = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var width in new[] { new GridLength(74), new GridLength(1, GridUnitType.Star), new GridLength(65) })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        card.Children.Add(row);
        Put(row, 0, Caption("降噪强度"));
        var strength = Put(row, 1, new Slider
        {
            Minimum = 3, Maximum = 24, TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1,
            LargeChange = 3, Value = original?.ReductionDb ?? 12
        });
        var reading = Put(row, 2, EditorReadout(""));
        reading.TextAlignment = TextAlignment.Right;
        reading.Foreground = BrushFor("Accent");
        dialog.Note("所有输出共用同一份频谱。建议从 12 dB 开始，弱音细节变少时降低强度。关闭过滤可对比原声。");
        dialog.Note("只保存频谱统计，不保存录音。音箱或功放自身产生的电流声无法在这里消除。");
        var status = dialog.Note("");
        status.MinHeight = 42;
        var restore = dialog.ActionButton("还原设置");
        var clear = dialog.ActionButton("清除样本");
        var close = dialog.ActionButton("关闭");
        var learn = dialog.ActionButton("采集底噪", primary: true);
        CancellationTokenSource? request = null;
        bool updating = false;

        void Feedback(string message, bool warning = false)
        {
            status.Text = message;
            status.Foreground = BrushFor(warning ? "Amber" : "Accent");
        }

        void Refresh()
        {
            updating = true;
            var noise = settings.Noise;
            var profile = noise?.Profile;
            bool idle = request == null;
            bool online = CurrentSource is { } input && input.IsInput != settings.Loopback;
            summary.Text = profile == null ? "尚未采集底噪" :
                $"底噪 {profile.LevelDb:F1} dBFS   ·   {profile.SampleRate / 1000d:0.#} kHz   ·   " +
                $"启用时增加约 {1000d * NoiseProfile.WindowSize(profile.SampleRate) / profile.SampleRate:F1} ms 延迟";
            summary.Foreground = BrushFor(profile == null ? "Dim" : "Text");
            toggle.IsChecked = noise?.Enabled == true;
            toggle.IsEnabled = idle && profile != null && (!NoiseRateChanged || toggle.IsChecked == true);
            if (noise != null) strength.Value = noise.ReductionDb;
            strength.IsEnabled = idle;
            reading.Text = $"{strength.Value:0} dB";
            learn.Content = profile == null ? "采集底噪" : "重新采集";
            learn.IsEnabled = idle && online && (!fromPhone || !running);
            close.Content = idle ? "关闭" : "停止采集";
            clear.IsEnabled = idle && noise != null;
            restore.IsEnabled = idle && original != noise;
            if (idle)
            {
                progress.Value = profile == null ? 0 : 1;
                if (!online) Feedback("输入设备离线，请检查连接。", true);
                else if (fromPhone && running) Feedback("请先停止输出，再采集手机底噪，避免录入音箱声音。", true);
                else if (NoiseRateChanged) Feedback("采样率已更改，已直通原声。请重新采集底噪。", true);
            }
            updating = false;
        }

        void Apply(NoiseSettings? noise, string message)
        {
            if (Commit(settings with { Noise = noise }))
            {
                UpdateNoiseButton();
                Feedback(message);
            }
            else Feedback("底噪数据无效，未更改配置。", true);
            Refresh();
        }

        strength.ValueChanged += (_, _) =>
        {
            if (updating) return;
            reading.Text = $"{strength.Value:0} dB";
            if (settings.Noise is { } noise)
                Apply(noise with { ReductionDb = (int)strength.Value }, "已更新降噪强度。");
        };
        toggle.Click += (_, _) =>
        {
            if (settings.Noise is not { } noise) return;
            bool enabled = toggle.IsChecked == true;
            Apply(noise with { Enabled = enabled }, enabled ? "底噪过滤已启用。" : "已切回原声，保留底噪频谱。");
        };
        restore.Click += (_, _) => Apply(original, "已恢复打开窗口时的设置。");
        clear.Click += (_, _) => Apply(null, "已清除当前样本并关闭过滤。");
        learn.Click += async (_, _) =>
        {
            if (request != null || !learn.IsEnabled) return;
            using var context = new CancellationTokenSource();
            request = context;
            Refresh();
            progress.Value = 0;
            Feedback("正在等待音源数据，请保持底噪稳定。");
            var report = new Progress<double>(fraction =>
            {
                if (request != context) return;
                progress.Value = fraction;
                Feedback(fraction >= 1 ? "正在分析底噪频谱…" : $"采集底噪中  ·  {fraction * 3:F1} / 3.0 秒");
            });
            try
            {
                var profile = fromPhone
                    ? await AudioDsp.Audio.InputNoiseCapture.LearnPhoneAsync(RequirePhone(), report, context.Token)
                    : await InputNoiseCapture.LearnAsync(settings.InputId, settings.Loopback, report, context.Token);
                context.Token.ThrowIfCancellationRequested();
                if (CurrentSource is not { } source || EngineSettings.StreamRate(source.SampleRate) != profile.SampleRate)
                    throw new InvalidOperationException("音源或采样率已变化，请重新采集。");
                Apply(new NoiseSettings(profile, true, (int)strength.Value), "已采集并启用底噪过滤。现在可以播放音乐试听。");
            }
            catch (OperationCanceledException) { Feedback("已停止采集，原设置保持不变。"); }
            catch (Exception error)
            {
                Feedback(error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005)
                    ? "无法访问音源，请检查 Windows 录音权限。" : error.Message, true);
            }
            finally
            {
                request = null;
                Refresh();
            }
        };
        close.Click += (_, _) =>
        {
            if (request == null) dialog.Close();
            else request.Cancel();
        };
        dialog.Closing += (_, closingArgs) =>
        {
            if (request == null) return;
            closingArgs.Cancel = true;
            request.Cancel();
        };
        Feedback(original == null ? "数字静音无需过滤。需要测量房间底噪时，请使用「一键校准」。" :
            original.Enabled ? "底噪过滤已启用。" : "已保留底噪频谱，当前直通原声。");
        Refresh();
        DevicesChanged += Refresh;
        try { dialog.ShowDialog(); }
        finally
        {
            DevicesChanged -= Refresh;
            request?.Cancel();
        }
    }
}
