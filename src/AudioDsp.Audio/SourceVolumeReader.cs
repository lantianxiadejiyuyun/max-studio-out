using AudioDsp.Core;
using NAudio.CoreAudioApi;
using System.Runtime.InteropServices;

namespace AudioDsp.Audio;

public sealed class SourceVolumeReader : IDisposable
{
    private MMDevice? endpoint;
    private DeviceInfo? target;
    private long retryAfter;

    public SourceVolume? Read(DeviceInfo? source)
    {
        if (target != source)
        {
            Dispose();
            target = source;
            retryAfter = 0;
        }
        if (source == null || Environment.TickCount64 < retryAfter) return null;
        try
        {
            endpoint ??= AudioDevices.Open(source.Id, source.IsInput ? DataFlow.Capture : DataFlow.Render);
            if (endpoint.State != DeviceState.Active) throw new InvalidOperationException("音量来源已离线。");
            var volume = endpoint.AudioEndpointVolume;
            double scalar = volume.MasterVolumeLevelScalar;
            if (!double.IsFinite(scalar) || scalar is < 0 or > 1)
                throw new InvalidOperationException("音量读数无效。");
            int percent = (int)Math.Round(100 * scalar);
            double relative = 20 * Math.Log10(Math.Max(1e-6, scalar));
            if (percent is > 0 and < 100)
            {
                try
                {
                    var range = volume.VolumeRange;
                    double db = volume.MasterVolumeLevel - range.MaxDecibels;
                    if (range.MaxDecibels > range.MinDecibels && double.IsFinite(db) && db <= 0)
                        relative = db;
                }
                catch (Exception error) when (error is COMException or NotSupportedException) { }
            }
            return new SourceVolume(source.Id, percent, volume.Mute, percent == 100 ? 0 : relative);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException
            or UnauthorizedAccessException or ArgumentException or IOException or InvalidCastException)
        {
            Dispose();
            retryAfter = Environment.TickCount64 + 1000;
            return null;
        }
    }

    public void Dispose()
    {
        var previous = endpoint;
        endpoint = null;
        try { previous?.Dispose(); }
        catch (COMException) { }
    }
}
