using AudioDsp.Core;

namespace AudioDsp.Audio;

public static partial class DelayCalibration
{
    private static int PlayPhoneSweep(OutputSettings route, SweepSignal signal, SweepChannel channel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var phone = SimulatedPhone.Ready;
        if (route.DeviceId != "sweep") throw new Exception("Incorrect sweep output");
        phone.Mix(signal.CreateOutput(phone.SampleRate, 1, route, channel), 0);
        return phone.SampleRate;
    }

    private static PlaybackTiming PlayPhoneDelay((string Id, string Name) reference, (string Id, string Name) other,
        CalibrationSignal signal, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var phone = SimulatedPhone.Ready;
        if (reference.Id != "first" || other.Id != "second") throw new Exception("Output order changed");
        int rate = phone.SampleRate;
        int skew = rate / 80;
        phone.Mix(signal.CreateOutput(rate, 1, false), 0);
        phone.Mix(signal.CreateOutput(rate, 1, true), skew + phone.DifferenceFrames);
        return new PlaybackTiming(new CalibrationClock(789123, 1, 0), rate,
            new CalibrationClock(789123 + skew * 1000d / rate, 1, 0), rate);
    }
}

internal sealed class SimulatedPhone(int rate = 48000) : IRemoteMicrophone
{
    [ThreadStatic] private static SimulatedPhone? ready;
    internal static SimulatedPhone Ready => ready ?? throw new Exception("Playback outside the ready callback");
    public int SampleRate => rate;
    internal int LeadMs { get; set; }
    internal int DifferenceFrames { get; set; }
    internal float Level { get; set; } = 0.02f;
    internal List<(string Title, int Duration)> Requests { get; } = [];
    internal List<float[]> Buffers { get; } = [];
    internal bool Cleared => Buffers.All(buffer => buffer.All(sample => sample == 0));
    internal Action? BeforeReturn { get; set; }
    internal float PlaybackPeak { get; private set; }

    internal void Mix(float[] samples, int offset)
    {
        int start = LeadMs * rate / 1000 + offset;
        var recording = Buffers[^1];
        for (int frame = 0; frame < samples.Length; frame++)
        {
            PlaybackPeak = Math.Max(PlaybackPeak, Math.Abs(samples[frame]));
            recording[start + frame] += 0.4f * samples[frame];
        }
    }

    public Task<float[]> RecordAsync(string title, int durationMs, Action<CancellationToken> play, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Requests.Add((title, durationMs));
        var recording = new float[(LeadMs + durationMs + 350) * rate / 1000];
        Buffers.Add(recording);
        PlaybackPeak = 0;
        if (durationMs == 3000)
        {
            float level = title.Contains("底噪") ? 0.0001f : Level;
            for (int frame = 0; frame < recording.Length; frame++)
                recording[frame] = level * (float)Math.Sin(Math.Tau * 500 * frame / rate);
        }
        else
        {
            ready = this;
            try { play(token); }
            finally { ready = null; }
        }
        BeforeReturn?.Invoke();
        return Task.FromResult(recording);
    }
}

internal sealed class Reports<T> : List<T>, IProgress<T>
{
    public void Report(T value) => Add(value);
}
