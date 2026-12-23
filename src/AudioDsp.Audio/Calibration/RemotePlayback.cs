using AudioDsp.Core;
using NAudio.CoreAudioApi;
using System.Diagnostics;

namespace AudioDsp.Audio;

public static partial class DelayCalibration
{
    private static int PlayPhoneSweep(OutputSettings route, SweepSignal signal, SweepChannel channel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var device = AudioDevices.Open(route.DeviceId, DataFlow.Render);
        CheckSweepDevice(device);
        CheckLevel(device, route.Name);
        using var client = device.AudioClient;
        var output = new Output(client, signal, route, channel);
        PlayRemote(client, output, null, null, SweepSignal.DurationMs, token);
        return output.SampleRate;
    }

    private static PlaybackTiming PlayPhoneDelay((string Id, string Name) reference, (string Id, string Name) other,
        CalibrationSignal signal, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var firstDevice = AudioDevices.Open(reference.Id, DataFlow.Render);
        using var secondDevice = AudioDevices.Open(other.Id, DataFlow.Render);
        CheckSweepDevice(firstDevice);
        CheckSweepDevice(secondDevice);
        CheckLevel(firstDevice, reference.Name);
        CheckLevel(secondDevice, other.Name);
        using var first = firstDevice.AudioClient;
        using var second = secondDevice.AudioClient;
        var left = new Output(first, signal, false);
        var right = new Output(second, signal, true);
        PlayRemote(first, left, second, right, signal.DurationMs, token);
        return new PlaybackTiming(CalibrationClock.Fit(left.Stamps, signal.DurationMs), left.SampleRate,
            CalibrationClock.Fit(right.Stamps, signal.DurationMs), right.SampleRate);
    }

    private static void PlayRemote(AudioClient first, Output reference, AudioClient? second, Output? other,
        int durationMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            long started = Stopwatch.GetTimestamp();
            first.Start();
            second?.Start();
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 60)
                throw new InvalidOperationException("设备启动耗时过长，请确认设备就绪后重试。");
            while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < durationMs)
            {
                token.ThrowIfCancellationRequested();
                reference.Pump();
                other?.Pump();
                token.WaitHandle.WaitOne(3);
            }
        }
        finally
        {
            if (second != null) Stop(second);
            Stop(first);
        }
    }
}
