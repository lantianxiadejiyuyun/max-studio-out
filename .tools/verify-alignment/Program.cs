using AudioDsp.Audio;
using AudioDsp.Core;
using System.Diagnostics;

int passed = 0, failed = 0;
void Run(string name, Action test)
{
    try
    {
        test();
        passed++;
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name} | {error}");
    }
}

void Reject(string name, Action test, bool cancelled = false)
{
    Run(name, () =>
    {
        try { test(); }
        catch (InvalidOperationException) when (!cancelled) { return; }
        catch (OperationCanceledException) when (cancelled) { return; }
        throw new Exception("Invalid measurement accepted");
    });
}

static void Check(bool condition, string detail)
{
    if (!condition) throw new Exception(detail);
}

static void Report(long start, long allocated, string detail)
{
    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    double memory = (GC.GetAllocatedBytesForCurrentThread() - allocated) / 1048576d;
    Console.WriteLine($"  {detail}, {elapsed:F1} ms, allocated {memory:F2} MiB");
}

static float[] Noise(int count, float level)
{
    var samples = new float[count];
    var random = new Random(9051);
    for (int frame = 0; frame < count; frame++)
        samples[frame] = level * (2 * random.NextSingle() - 1);
    return samples;
}

static void Mix(float[] recording, float[] source, double start, double step, float gain)
{
    for (int frame = Math.Max(0, (int)Math.Ceiling(start)); frame < recording.Length; frame++)
    {
        double position = (frame - start) * step;
        int index = (int)position;
        if (index >= source.Length - 1) break;
        double fraction = position - index;
        recording[frame] += (float)(gain * (source[index] * (1 - fraction) + source[index + 1] * fraction));
    }
}

var cancelled = new CancellationToken(true);
foreach (bool bass in new[] { false, true })
{
    string mode = bass ? "bass" : "wide";
    var signal = new CalibrationSignal(bass);
    foreach (var (rate, firstRate, secondRate, lead, skew, drift, difference) in new[]
    {
        (16000, 48000, 44100, 0, 17.25, 0.0, 6.35),
        (44100, 44100, 96000, 216, -8.13, 0.00023, -17.72),
        (48000, 96000, 44100, 1932, 25.72, -0.00067, 0.0),
        (48000, 44100, 48000, 353, -15.6, 0.0015, 278.1),
        (96000, 48000, 96000, 4017, 12.3, -0.0013, -267.4),
        (192000, 44100, 192000, 15650 - signal.DurationMs, 4.45, 0.0, 2.05)
    })
    {
        Run($"{mode} {firstRate}/{secondRate} -> {rate} Hz, lead {lead} ms, expected {difference:F2} ms", () =>
        {
            var reference = new CalibrationClock(87312345.625, 1.00054, 0.012);
            var other = new CalibrationClock(reference.OriginMs + skew, 0.99929, 0.023);
            double phoneClock = 1 + drift;
            double baseline = 21.5 + Math.Max(0, -difference);
            int count = (int)Math.Round((lead + signal.DurationMs + 350d) * rate / (1000 * phoneClock));
            var recording = Noise(count, bass ? 0.00025f : 0.0012f);
            Mix(recording, signal.CreateOutput(firstRate, 1, false), (lead + baseline) * rate / (1000 * phoneClock),
                firstRate * phoneClock / (rate * reference.Rate), 0.21f);
            Mix(recording, signal.CreateOutput(secondRate, 1, true),
                (lead + skew + baseline + difference) * rate / (1000 * phoneClock),
                secondRate * phoneClock / (rate * other.Rate), -0.17f);
            long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
            var result = signal.AnalyzeRemote(recording, rate, reference, firstRate, other, secondRate, default);
            double error = result.DifferenceMs - difference;
            Report(start, allocated, $"error {error:F5} ms, confidence {result.Confidence:F2}");
            Check(Math.Abs(error) < (bass ? 0.12 : 0.025), $"delay error {error:F5} ms");
            Check(result.Confidence >= 0.70 && result.Confidence <= 1, result.Message);
        });
    }

    const int rateHz = 48000;
    var clock = new CalibrationClock(61700, 1, 0.01);
    var first = signal.CreateOutput(rateHz, 1, false);
    var second = signal.CreateOutput(rateHz, 1, true);
    int length = first.Length + rateHz;
    int offset = rateHz / 2;
    var valid = new float[length];
    Mix(valid, first, offset, 1, 0.2f);
    Mix(valid, second, offset + 211, 1, 0.2f);
    CalibrationResult Measure(float[] recording) =>
        signal.AnalyzeRemote(recording, rateHz, clock, rateHz, clock, rateHz, default);
    Run($"{mode} repeated lead at nominal clocks", () =>
    {
        var shifted = new float[length + 2 * rateHz];
        valid.CopyTo(shifted, 2 * rateHz);
        double delay = Measure(valid).DifferenceMs;
        Check(Math.Abs(delay - 211 / 48d) < 0.025, "wrong nominal delay");
        Check(Math.Abs(Measure(shifted).DifferenceMs - delay) < 0.002, "delay changed with lead");
    });
    Reject($"{mode} missing second route", () => Measure(first));
    Reject($"{mode} missing reference", () => Measure(second));
    Reject($"{mode} excessive phone drift", () =>
    {
        var drifting = new float[length];
        Mix(drifting, valid, 0, 1.006, 1);
        Measure(drifting);
    });
    Reject($"{mode} out of range", () =>
    {
        var delayed = new float[length];
        Mix(delayed, first, offset, 1, 0.2f);
        Mix(delayed, second, offset + rateHz * 323 / 1000, 1, 0.2f);
        Measure(delayed);
    });
    Reject($"{mode} narrow tone", () =>
    {
        var tone = new float[length];
        for (int frame = 0; frame < length; frame++)
            tone[frame] = 0.05f * (float)Math.Sin(Math.Tau * (bass ? 75 : 1100) * frame / rateHz);
        Measure(tone);
    });
    if (!bass)
        Reject("wide repeated measurement", () => Measure([.. valid, .. valid]));
    Reject($"{mode} missing middle round", () =>
    {
        var missing = valid.ToArray();
        Array.Clear(missing, offset + signal.FrameAt(rateHz, 3), bass ? 39000 : 5000);
        Measure(missing);
    });
    Reject($"{mode} inconsistent middle round", () =>
    {
        var shifted = valid.ToArray();
        int begin = offset + signal.FrameAt(rateHz, 2);
        Array.Copy(shifted, begin, shifted, begin + 480, bass ? 38400 : 4608);
        Array.Clear(shifted, begin, 480);
        Measure(shifted);
    });
    Reject($"{mode} equally strong echoes", () =>
    {
        var echoes = valid.ToArray();
        Mix(echoes, second, offset + 211 + 2400, 1, 0.2f);
        Measure(echoes);
    });
    Reject($"{mode} unmatched clocks", () =>
        signal.AnalyzeRemote(valid, rateHz, clock, rateHz, clock with { OriginMs = 0 }, rateHz, default));
    Reject($"{mode} excessive jitter", () =>
        signal.AnalyzeRemote(valid, rateHz, clock with { JitterMs = 0.6 }, rateHz, clock, rateHz, default));
    Reject($"{mode} bad clock rate", () =>
        signal.AnalyzeRemote(valid, rateHz, clock, rateHz, clock with { Rate = double.NaN }, rateHz, default));
    Reject($"{mode} silence", () => Measure(new float[length]));
    Reject($"{mode} noise", () => Measure(Noise(length, 0.02f)));
    Reject($"{mode} truncated", () => Measure(valid[..(first.Length - 1)]));
    Reject($"{mode} invalid sample", () => { var bad = valid.ToArray(); bad[^1] = float.NaN; Measure(bad); });
    Reject($"{mode} cancelled", () =>
        signal.AnalyzeRemote(valid, rateHz, clock, rateHz, clock, rateHz, cancelled), true);
}

foreach (var (rate, low, high, lead, drift) in new[]
{
    (16000, 80, 7000, 0, 0d),
    (44100, 25, 100, 763, 0d),
    (48000, 80, 16000, 1547, 0d),
    (48000, 20, 20000, 3840, 0.00015),
    (48000, 8000, 16000, 335, 0d),
    (44100, 10000, 20000, 301, 0d),
    (96000, 8000, 16000, 231, 0.0001),
    (48000, 20, 40, 190, 0d),
    (96000, 25, 80, 2769, -0.00024),
    (192000, 80, 16000, 10150, 0d)
})
{
    Run($"sweep {low}-{high} Hz @ {rate} Hz, lead {lead} ms, drift {drift * 1e6:F0} ppm", () =>
    {
        var route = new OutputSettings
        {
            HighPass = new(true, low, 24, FilterType.LinkwitzRiley),
            LowPass = new(true, high, 24, FilterType.LinkwitzRiley)
        };
        route.Eq[1] = new(true, Math.Sqrt(low * high), -4, 1.4);
        var signal = new SweepSignal(low, high, -30);
        var template = signal.CreateOutput(rate, 1, route);
        int offset = lead * rate / 1000 + (lead == 0 ? 0 : 7);
        var recording = Noise(template.Length + (lead + 350) * rate / 1000, 0.00006f);
        Mix(recording, template, offset, 1 + drift, -0.3f);
        long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        var aligned = RemoteAlignment.CropSweep(recording, rate, template, default);
        int actual = recording.AsSpan().IndexOf(aligned.AsSpan(0, 16));
        Report(start, allocated, $"offset error {actual - offset} frames");
        Check(aligned.Length == template.Length && recording.AsSpan(actual, aligned.Length).SequenceEqual(aligned),
            "crop was modified or shortened");
        Check(Math.Abs(actual - offset) <= (drift != 0 ? rate * 0.002 : high <= 100 ? 2 : 0), "incorrect start");
        if (rate == 48000 && low <= 80)
        {
            var response = signal.Analyze(aligned, rate, rate, route, default);
            Check(response.SignalToNoiseDb > 20 && double.IsFinite(response.LevelDb), "unusable frequency response");
        }
    });
}

foreach (var (outputRate, rate, low, high) in new[] { (44100, 48000, 80, 16000), (96000, 44100, 25, 120) })
{
    Run($"filtered sweep {outputRate} -> {rate} Hz with DC, room echo and noise", () =>
    {
        var route = new OutputSettings { LowPass = new(true, high, 24, FilterType.LinkwitzRiley) };
        route.Eq[0] = new(true, low * 1.6, 5, 2);
        var signal = new SweepSignal(low, high, -30);
        var source = signal.CreateOutput(outputRate, 1, route);
        var template = new SweepSignal(low, high, -30).CreateOutput(rate, 1, route);
        int offset = rate * 2 + 15;
        var recording = Noise(offset + template.Length + rate * 3 / 4, 0.0001f);
        for (int index = 0; index < recording.Length; index++) recording[index] += 0.01f;
        Mix(recording, source, offset, (double)outputRate / rate, 0.22f);
        Mix(recording, source, offset + rate * 0.023, (double)outputRate / rate, 0.03f);
        var aligned = RemoteAlignment.CropSweep(recording, rate, template, default);
        int position = recording.AsSpan().IndexOf(aligned.AsSpan(0, 16));
        Check(Math.Abs(position - offset) < rate * 0.001, $"misaligned by {position - offset} frames");
        var response = signal.Analyze(aligned, rate, outputRate, route, default);
        Check(response.SignalToNoiseDb > 20 && double.IsFinite(response.LevelDb), "poor response");
    });
}

const int sweepRate = 48000;
var target = new SweepSignal(80, 16000, -30).CreateOutput(sweepRate, 1, new OutputSettings());
float[] Crop(float[] recording) => RemoteAlignment.CropSweep(recording, sweepRate, target, default);
Reject("sweep silence", () => Crop(new float[target.Length + sweepRate]));
Reject("sweep noise", () => Crop(Noise(target.Length + sweepRate, 0.01f)));
Reject("sweep clipped", () => { var clipped = target.ToArray(); clipped[0] = 1; Crop(clipped); });
Reject("sweep short", () => Crop(target[..^1]));
Reject("sweep exceeds 16 s", () => Crop(new float[16 * sweepRate + 1]));
Reject("sweep missing tail", () =>
{
    var truncated = new float[target.Length + sweepRate / 2];
    Mix(truncated, target, sweepRate * 0.7, 1, 1);
    Crop(truncated);
});
Reject("sweep duplicated", () => Crop([.. target, .. target]));
Reject("sweep ambiguous reflections", () =>
{
    var echoes = new float[target.Length + sweepRate];
    Mix(echoes, target, 3200, 1, 1);
    Mix(echoes, target, 5600, 1, 1);
    Crop(echoes);
});
Reject("sweep only first second", () =>
{
    var fragment = new float[target.Length + sweepRate];
    Array.Copy(target, 0, fragment, sweepRate / 2, sweepRate * 17 / 10);
    Crop(fragment);
});
Reject("sweep tone", () =>
{
    var hum = new float[target.Length + sweepRate];
    for (int index = 0; index < hum.Length; index++)
        hum[index] = 0.01f * (float)Math.Sin(Math.Tau * 80 * index / sweepRate);
    Crop(hum);
});
Reject("wrong sweep", () => Crop(new SweepSignal(25, 200, -30).CreateOutput(sweepRate, 1, new OutputSettings())));
Reject("invalid template length", () => RemoteAlignment.CropSweep(target, sweepRate, target[..^1], default));
Reject("sweep cancelled", () => RemoteAlignment.CropSweep(target, sweepRate, target, cancelled), true);
Run("phone quiet sample with extra lead and tail converted and erased", () =>
{
    var source = new RemoteNoise(Noise(4 * sweepRate, 0.002f));
    var floor = DelayCalibration.RemoteAmbient(source, "采集环境底噪", default).GetAwaiter().GetResult();
    Check(floor.LevelDb is > -60 and < -58 && floor.SampleRate == sweepRate && floor.BandPower(90) > 0,
        "unreliable ambient estimate");
    Check(source.Cleared, "noise PCM not erased");
});
Run("phone ambient measurement rejects and clears invalid buffer", () =>
{
    var source = new RemoteNoise(Noise(sweepRate, 0.001f));
    try { DelayCalibration.RemoteAmbient(source, "采集环境底噪", default).GetAwaiter().GetResult(); }
    catch (InvalidOperationException) when (source.Cleared) { return; }
    throw new Exception("incomplete capture accepted or not cleared");
});
Reject("phone quiet measurement cancellation", () =>
{
    var source = new RemoteNoise(new float[3 * sweepRate]);
    DelayCalibration.RemoteAmbient(source, "采集环境底噪", cancelled).GetAwaiter().GetResult();
}, true);
Run("phone check, silence, overload and reuse without playback", () =>
{
    var phone = new SimulatedPhone(16000);
    var peaks = new Reports<float>();
    foreach (float level in new[] { 0.025f, 0f, 1f, 0.02f })
    {
        phone.Level = level;
        var result = DelayCalibration.CheckMicrophoneAsync(phone, peaks, default).GetAwaiter().GetResult();
        Check(result.Detected == (level is > 0 and < 1) && result.Peak == level && peaks[^1] == level, "check result");
        Check(phone.Requests[^1].Duration == 3000 && phone.Requests[^1].Title.Contains("说话"), "check prompt");
        Check(phone.PlaybackPeak == 0 && phone.Cleared, "unexpected output or retained audio");
    }
});
foreach (bool bass in new[] { false, true })
{
    Run($"phone delay API, bass={bass}, independent of network lead and output start skew", () =>
    {
        var phone = new SimulatedPhone { DifferenceFrames = bass ? -321 : 211 };
        double expected = phone.DifferenceFrames * 1000.0 / phone.SampleRate;
        var peaks = new Reports<float>();
        var progress = new Reports<string>();
        foreach (int lead in new[] { 31, 2407 })
        {
            phone.LeadMs = lead;
            int? db = lead == 31 ? null : -32;
            var result = DelayCalibration.MeasureAsync(phone, "first", "second", progress, default, bass, db, peaks)
                .GetAwaiter().GetResult();
            Console.WriteLine($"  lead {lead} ms, expected {expected:F5} ms, measured {result.DifferenceMs:F5} ms");
            Check(Math.Abs(result.DifferenceMs - expected) < 0.025 && result.Confidence > 0.7, result.Message);
            Check(phone.Requests[^1].Duration == (bass ? 8500 : 3900), "wrong delay duration");
            double amplitude = Math.Pow(10, (db ?? DelayCalibration.DefaultLevelDb(bass)) / 20.0);
            Check(Math.Abs(phone.PlaybackPeak / amplitude - 1) < 0.001, "incorrect output level");
            Check(peaks[^1] > 0 && progress[^1].Contains("时钟") && phone.Cleared, "progress or cleanup");
        }
    });
}
Run("phone sweep API reuses session with ambient enabled then disabled", () =>
{
    var phone = new SimulatedPhone { LeadMs = 1250 };
    var route = new OutputSettings { DeviceId = "sweep" };
    var peaks = new Reports<float>();
    var progress = new Reports<string>();
    var filtered = DelayCalibration.MeasureSweepAsync(phone, route, 100, 8000, -30, progress, peaks, default)
        .GetAwaiter().GetResult();
    Check(filtered.AmbientDb is > -84 and < -82 && filtered.SignalToNoiseDb > 30, "ambient not used");
    Check(progress.Any(text => text.Contains("底噪")) && progress[^1].Contains("对齐"), "progress missing");
    Check(phone.Cleared && peaks.Count == 2 && peaks[1] > peaks[0], "ambient or sweep PCM retained");
    phone.LeadMs = 47;
    var clean = DelayCalibration.MeasureSweepAsync(phone, route, 100, 8000, -30, progress, peaks, default, false)
        .GetAwaiter().GetResult();
    Check(clean.AmbientDb == null && phone.Requests.Select(request => request.Duration).SequenceEqual([3000, 5500, 5500]),
        "unexpected ambient recording");
    Check(clean.Points[0].Frequency == 100 && Math.Abs(clean.Points[^1].Frequency - 8000) < 0.001 &&
        clean.Points.Count(point => Math.Abs(point.MeasuredDb) < 0.1) > clean.Points.Length * 0.95, "incorrect sweep");
    Check(phone.Cleared && peaks.Count == 3, "sweep PCM retained");
});
Run("phone cancellation after upload clears PCM and releases the shared lock", () =>
{
    using var cancel = new CancellationTokenSource();
    var phone = new SimulatedPhone { BeforeReturn = cancel.Cancel };
    try
    {
        DelayCalibration.MeasureAsync(phone, "first", "second", null, cancel.Token).GetAwaiter().GetResult();
        throw new Exception("cancelled upload accepted");
    }
    catch (OperationCanceledException error) when (error.CancellationToken == cancel.Token) { }
    Check(phone.Cleared, "cancelled PCM retained");
    phone.BeforeReturn = null;
    Check(DelayCalibration.CheckMicrophoneAsync(phone, null, default).GetAwaiter().GetResult().Detected, "lock retained");
});
Run("phone delay rejects invalid parameters before recording", () =>
{
    var phone = new SimulatedPhone();
    foreach (var (firstId, secondId, bass, db) in new[] { ("", "other", false, -30), ("Twin", "TWIN", false, -30),
        ("first", "second", true, -17), ("first", "second", false, -55) })
    {
        try
        {
            DelayCalibration.MeasureAsync(phone, firstId, secondId, null, default, bass, db).GetAwaiter().GetResult();
            throw new Exception("invalid arguments accepted");
        }
        catch (ArgumentException) { }
    }
    Check(phone.Requests.Count == 0, "phone used for invalid parameters");
});
Console.WriteLine($"Offline alignment checks passed {passed}, failed {failed}");
return failed == 0 ? 0 : 1;

internal sealed class RemoteNoise(float[] samples) : IRemoteMicrophone
{
    public int SampleRate => 48000;
    public bool Cleared => samples.All(sample => sample == 0);
    public Task<float[]> RecordAsync(string title, int durationMs, Action<CancellationToken> play, CancellationToken token)
    {
        if (!title.Contains("底噪") || durationMs != 3000) throw new Exception("wrong recording request");
        if (token.IsCancellationRequested) play(token);
        return Task.FromResult(samples);
    }
}
