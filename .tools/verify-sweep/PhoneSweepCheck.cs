using AudioDsp.Audio;
using AudioDsp.Core;

internal static class PhoneSweepCheck
{
    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class Phone : IRemoteMicrophone
    {
        public int SampleRate { get; set; } = 48000;
        internal List<int> Durations { get; } = [];
        internal Queue<float[]> Recordings { get; } = [];
        internal TaskCompletionSource? Waiting { get; init; }
        internal Action? OnReturn { get; set; }

        public Task<float[]> RecordAsync(string title, int durationMs, Action<CancellationToken> play, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Durations.Add(durationMs);
            if (Waiting != null && durationMs == 3000 && title.Contains("底噪"))
            {
                Waiting.SetResult();
                play(token);
                throw new Exception("Ambient timer was not cancelled");
            }
            if (!Recordings.TryDequeue(out var samples)) throw new Exception("Unexpected recording request");
            OnReturn?.Invoke();
            return Task.FromResult(samples);
        }
    }

    private static async Task Expect<TException>(Task operation) where TException : Exception
    {
        try { await operation; }
        catch (TException) { return; }
        throw new Exception($"Missing {typeof(TException).Name}");
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var route = new OutputSettings { DeviceId = "synthetic" };
        Task<SweepResult> Sweep(Phone phone, CancellationToken token = default, bool filter = true,
            IProgress<float>? peaks = null) =>
            DelayCalibration.MeasureSweepAsync(phone, route, 100, 8000, -30, null, peaks, token, filter);

        var invalid = new Phone { SampleRate = 16000 };
        await Expect<InvalidOperationException>(Sweep(invalid));
        invalid.SampleRate = 48000;
        await Expect<ArgumentException>(DelayCalibration.MeasureSweepAsync(invalid, route, 80, 159, -30, null, null, default));
        await Expect<ArgumentException>(DelayCalibration.MeasureSweepAsync(invalid, route, 80, 8000, -17, null, null, default));
        await Expect<ArgumentException>(DelayCalibration.MeasureSweepAsync(invalid, route with { DeviceId = "" },
            80, 8000, -30, null, null, default));
        var cancelled = new CancellationToken(true);
        await Expect<OperationCanceledException>(Sweep(invalid, cancelled));
        await Expect<OperationCanceledException>(DelayCalibration.CheckMicrophoneAsync(invalid, null, cancelled));
        await Expect<OperationCanceledException>(DelayCalibration.MeasureAsync(invalid, "one", "two", null, cancelled));
        check(invalid.Durations.Count == 0, "phone validation and pre-cancellation precede recording");

        var blocked = new Phone { Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var stop = new CancellationTokenSource();
        var pending = Sweep(blocked, stop.Token);
        try
        {
            await blocked.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Expect<InvalidOperationException>(Sweep(invalid, filter: false));
            await Expect<InvalidOperationException>(DelayCalibration.CheckMicrophoneAsync(invalid, null, default));
            await Expect<InvalidOperationException>(DelayCalibration.MeasureAsync(invalid, "first", "second", null, default));
            check(invalid.Durations.Count == 0, "ambient stage excludes all competing phone measurements");
        }
        finally { stop.Cancel(); }
        await Expect<OperationCanceledException>(pending);
        check(blocked.Durations.SequenceEqual([3000]), "cancelled quiet wait does not trigger a sweep");

        var phone = new Phone();
        float[] Buffer(int seconds, float value) => Enumerable.Repeat(value, phone.SampleRate * seconds).ToArray();
        var shortRoom = Buffer(1, 0.001f);
        phone.Recordings.Enqueue(shortRoom);
        await Expect<InvalidOperationException>(Sweep(phone));
        check(shortRoom.All(value => value == 0) && phone.Durations.SequenceEqual([3000]),
            "short ambient rejected and erased without playback");

        var room = Buffer(3, 0.001f);
        var bad = Buffer(6, 0.002f);
        bad[^1] = float.NaN;
        phone.Recordings.Enqueue(room);
        phone.Recordings.Enqueue(bad);
        await Expect<InvalidOperationException>(Sweep(phone));
        check(room.All(value => value == 0) && bad.All(value => value == 0) &&
            phone.Durations.SequenceEqual([3000, 3000, 5500]), "bad sweep clears both recordings");

        var oversized = Buffer(17, 0.001f);
        phone.Recordings.Enqueue(oversized);
        await Expect<InvalidOperationException>(Sweep(phone, filter: false));
        check(phone.Durations[^1] == 5500 && oversized.All(value => value == 0),
            "ambient disabled skips quiet capture, rejects upload exceeding 16 seconds");

        using var between = new CancellationTokenSource();
        var quiet = Buffer(3, 0.001f);
        phone.Recordings.Enqueue(quiet);
        int before = phone.Durations.Count;
        await Expect<OperationCanceledException>(Sweep(phone, between.Token, peaks: new Reporter<float>(_ => between.Cancel())));
        check(phone.Durations.Count == before + 1 && quiet.All(value => value == 0),
            "cancellation after ambient upload releases PCM and lock");

        var changed = Buffer(3, 0.005f);
        phone.Recordings.Enqueue(changed);
        phone.OnReturn = () => phone.SampleRate = 44100;
        await Expect<InvalidOperationException>(Sweep(phone));
        check(changed.All(value => value == 0), "reject phone rate change during recording");

        phone.OnReturn = null;
        var silence = Buffer(3, 0);
        phone.Recordings.Enqueue(silence);
        var result = await DelayCalibration.CheckMicrophoneAsync(phone, null, default);
        check(!result.Detected && result.Peak == 0 && result.Message.Contains("手机"),
            "same phone can be checked after failure, silence is a diagnostic result");
    }
}
