using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace AudioDsp.Audio;

public interface IPlaybackVolume : IDisposable
{
    DeviceVolume Read();
    void SetPercent(int percent);
    void SetMuted(bool muted);
}

internal interface ICalibrationVolume : IDisposable
{
    EndpointLevel ReadLevel();
    void SetDb(double db);
}

public sealed record DeviceVolume(int Percent, bool Muted)
{
    public static DeviceVolume? ReadMicrophone(string id)
    {
        using var device = AudioDevices.Open(id, DataFlow.Capture);
        return Read(device);
    }

    internal static DeviceVolume? Read(MMDevice device)
    {
        try
        {
            var volume = device.AudioEndpointVolume;
            return new DeviceVolume((int)Math.Round(volume.MasterVolumeLevelScalar * 100), volume.Mute);
        }
        catch (Exception error) when (error is COMException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IPlaybackVolume OpenPlayback(string id) => Open(id, calibration: false);

    internal static ICalibrationVolume OpenCalibration(string id) => Open(id, calibration: true);

    private static PlaybackVolume Open(string id, bool calibration)
    {
        bool IsVirtual(string name) => InputEndpoint.IsCable(name) || calibration &&
            (name.Contains("VB-CABLE", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("虚拟", StringComparison.Ordinal));

        var device = AudioDevices.Open(id, DataFlow.Render);
        try
        {
            if (IsVirtual(device.FriendlyName) || IsVirtual(device.DeviceFriendlyName))
                throw new InvalidOperationException("请选择物理播放设备。");
            return new PlaybackVolume(device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private sealed class PlaybackVolume(MMDevice device) : IPlaybackVolume, ICalibrationVolume
    {
        public DeviceVolume Read() => DeviceVolume.Read(device)
            ?? throw new InvalidOperationException("无法读取 Windows 设备音量。");

        public EndpointLevel ReadLevel()
        {
            var volume = device.AudioEndpointVolume;
            var range = volume.VolumeRange;
            return new EndpointLevel(volume.MasterVolumeLevel, range.MinDecibels, range.IncrementDecibels,
                (int)Math.Round(volume.MasterVolumeLevelScalar * 100), volume.Mute);
        }

        public void SetDb(double db)
        {
            var volume = device.AudioEndpointVolume;
            var range = volume.VolumeRange;
            if (!double.IsFinite(db) || db < range.MinDecibels || db > range.MaxDecibels)
                throw new ArgumentOutOfRangeException(nameof(db), "超出 Windows 设备音量的 dB 范围。");
            volume.MasterVolumeLevel = (float)db;
        }

        public void SetPercent(int percent)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(percent);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = percent / 100f;
        }

        public void SetMuted(bool muted) => device.AudioEndpointVolume.Mute = muted;

        public void Dispose() => device.Dispose();
    }
}
