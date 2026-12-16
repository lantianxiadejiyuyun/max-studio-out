using AudioDsp.Audio;
using AudioDsp.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AudioDsp.Desktop;

public partial class MainWindow
{
    private DeviceInfo? volumeSource;
    private SourceVolume? displayedVolume;
    private event Action? MasterLevelChanged;
    private SourceVolume? TrackedVolume => host.SourceVolume is { } level && level.DeviceId == volumeSource?.Id ? level : null;

    private void BindSourceVolume()
    {
        var choices = Routing.VolumeSources(settings, Available);
        volumeSource = settings.VolumeSourceId.Length == 0 ? choices.FirstOrDefault() :
            choices.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, settings.VolumeSourceId));
        host.TrackSource(volumeSource);
        RefreshSourceVolume(true);
    }

    private void RefreshSourceVolume(bool force = false)
    {
        var volume = TrackedVolume;
        if (!force && displayedVolume == volume) return;
        displayedVolume = volume;
        bool linked = settings.VolumeMode != VolumeMode.Manual;
        bool follow = settings.VolumeMode == VolumeMode.Follow;
        var level = Routing.Master(settings, volume);
        WindowsVolume.Visibility = FollowWindows.Visibility = settings.InputId == Routing.PhoneId
            ? Visibility.Collapsed : Visibility.Visible;
        WindowsVolume.Content = volume == null ? "Windows —  ▾" :
            $"Windows {volume.Percent}%{(volume.Muted ? " 静音" : "")}  ▾";
        WindowsVolume.Foreground = BrushFor(volume is { Muted: false, Percent: > 0 } ? "Accent" : "Amber");
        WindowsVolume.ToolTip = $"{volumeSource?.Name ?? "音量来源不可用"}\n点击选择要读取的 Windows 设备和跟随方式。";
        FollowWindows.Content = settings.VolumeMode == VolumeMode.MuteOnly ? "仅跟随静音" : "主音量跟随";
        FollowWindows.IsChecked = linked;
        FollowWindows.IsEnabled = linked || volume != null;
        MasterCaption.Text = follow ? $"上限 {settings.MasterDb:0.#} dB" : "主音量";
        MasterValue.Text = linked && level.Muted ? "已静音" : $"{level.Db:0.0} dB";
        MasterValue.Foreground = BrushFor(linked && level.Muted ? "Amber" : "Accent");
        Master.ToolTip = follow ? "拖动设置 Windows 100% 时的上限。下方细线和右上角数值显示跟随后实际主音量。" : "调整 AudioDSP 主音量";
        EffectiveMaster.Visibility = follow ? Visibility.Visible : Visibility.Collapsed;
        EffectiveMaster.Value = level.Muted ? -60 : Math.Max(-60, level.Db);
        MasterLevelChanged?.Invoke();
    }

    private void ToggleSourceVolume(object sender, RoutedEventArgs args)
    {
        bool follow = FollowWindows.IsChecked == true;
        if (follow && (volumeSource == null || TrackedVolume == null))
        {
            RefreshSourceVolume(true);
            Notify("暂时无法读取音源音量，请点击「Windows」检查设备。", true);
            return;
        }
        SetVolumeMode(follow ? VolumeMode.Follow : VolumeMode.Manual, volumeSource);
    }

    private void SetVolumeMode(VolumeMode mode, DeviceInfo? source)
    {
        var next = settings with { VolumeMode = mode, VolumeSourceId = source?.Id ?? "" };
        if (!Commit(next)) return;
        BindSourceVolume();
        Notify(mode switch
        {
            VolumeMode.Follow => $"主音量跟随 {source!.Name}，上限 {settings.MasterDb:0.#} dB。点击「Windows」更改来源。",
            VolumeMode.MuteOnly => $"仅跟随 {source!.Name} 的静音和零音量。",
            _ => $"已恢复手动主音量 {settings.MasterDb:0.#} dB。"
        });
    }

    private void OpenSourceVolume(object sender, RoutedEventArgs args)
    {
        if (!ready || busy || closing) return;
        var dialog = new ToolWindow(this, "Windows 音量跟随", 568);
        dialog.Note("音量来源", "Text");
        var source = new ComboBox { SelectedValuePath = nameof(Choice.Id) };
        dialog.Body.Children.Add(source);
        var reading = dialog.Note("", "Accent");
        dialog.Note("跟随方式", "Text");
        var mode = new ComboBox
        {
            ItemsSource = new[] { "手动主音量", "跟随 Windows 音量和静音", "仅跟随静音和零音量" },
            SelectedIndex = (int)settings.VolumeMode
        };
        dialog.Body.Children.Add(mode);
        var preview = dialog.Note("", "Accent");
        if (CurrentSource is { } current && Routing.IsCable(current))
            dialog.Note("用键盘音量键调节虚拟声卡时，选播放器使用的 CABLE Input。要跟随 Windows 录音音量，请选 CABLE Output。");
        dialog.Note("100% 时使用主音量滑块设置的上限。若 Windows 已经改变了音源本身的响度，可选「仅跟随静音和零音量」避免重复衰减。");
        dialog.Note("只读取 Windows 音量，不改系统或音箱设置。读取失败时，跟随模式自动静音。");
        dialog.ActionButton("取消", (_, _) => dialog.Close());
        var save = dialog.ActionButton("应用", primary: true);
        using var reader = new SourceVolumeReader();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        DeviceInfo? selectedSource = null;

        void Preview()
        {
            selectedSource = Available.FirstOrDefault(item => item.Id == source.SelectedValue as string);
            var volume = reader.Read(selectedSource);
            var selection = (VolumeMode)mode.SelectedIndex;
            save.IsEnabled = selection == VolumeMode.Manual || volume != null;
            reading.Text = volume == null ? "无法读取此设备的音量，请检查设备连接。" :
                $"Windows  {volume.Percent}%   ·   {(volume.Muted ? "已静音" : "未静音")}   ·   相对满音量 {volume.RelativeDb:F1} dB";
            reading.Foreground = BrushFor(volume == null ? "Amber" : "Accent");
            var candidate = settings with { VolumeMode = selection, VolumeSourceId = selectedSource?.Id ?? "" };
            var master = Routing.Master(candidate, volume);
            preview.Text = master.Muted ? "当前输出将静音" :
                $"当前主音量将为 {master.Db:F1} dB   ·   滑块上限 {candidate.MasterDb:0.#} dB";
        }

        void Refresh()
        {
            string? previous = source.ItemsSource == null ? volumeSource?.Id : source.SelectedValue as string;
            var choices = Routing.VolumeSources(settings, Available);
            source.ItemsSource = choices.Select(item => new Choice(item.Id, item.Name,
                $"{(item.IsInput ? "录音端" : "播放端")}  ·  {item.Name}{(item.IsDefault ? "  [默认]" : "")}")).ToArray();
            source.SelectedValue = previous;
            Preview();
        }

        timer.Tick += (_, _) => Preview();
        source.SelectionChanged += (_, _) => Preview();
        mode.SelectionChanged += (_, _) => Preview();
        save.Click += (_, _) =>
        {
            Preview();
            if (!save.IsEnabled) return;
            SetVolumeMode((VolumeMode)mode.SelectedIndex, selectedSource);
            dialog.Close();
        };
        Refresh();
        DevicesChanged += Refresh;
        timer.Start();
        try { dialog.ShowDialog(); }
        finally
        {
            timer.Stop();
            DevicesChanged -= Refresh;
        }
    }
}
