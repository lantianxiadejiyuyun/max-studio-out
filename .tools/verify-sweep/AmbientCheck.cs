using AudioDsp.Audio;
using AudioDsp.Core;

internal static class AmbientCheck
{
    private static float[] Tone(int rate, int durationMs, double amplitude, double hz = 1000, double dc = 0)
    {
        var mono = new float[(int)((long)rate * durationMs / 1000)];
        for (int frame = 0; frame < mono.Length; frame++)
            mono[frame] = (float)(dc + amplitude * Math.Sin(Math.Tau * hz * frame / rate));
        return mono;
    }

    private static double At(SweepResult result, double hz) =>
        result.Points.MinBy(point => Math.Abs(point.Frequency - hz))!.MeasuredDb;

    internal static void Run(Action<bool, string> check)
    {
        void Reject(Action test, string expected, string label)
        {
            try { test(); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected))
            {
                check(true, label);
                return;
            }
            throw new InvalidOperationException("Unexpected success: " + label);
        }

        var cancelled = new CancellationToken(true);
        void Cancel(Action test, string label)
        {
            try { test(); }
            catch (OperationCanceledException error) when (error.CancellationToken == cancelled)
            {
                check(true, label);
                return;
            }
            throw new InvalidOperationException("Cancellation ignored: " + label);
        }

        foreach (var (rate, duration) in new[] { (16000, 2500), (44100, 3000), (48000, 6250), (96000, 3000), (192000, 2500) })
        {
            const double amplitude = 0.001;
            var mono = Tone(rate, duration, amplitude, dc: 0.0125);
            var ambient = AmbientNoise.Learn(mono, rate, default);
            check(Math.Abs(ambient.LevelDb - 10 * Math.Log10(amplitude * amplitude / 2)) < 0.001,
                $"RMS dBFS excludes DC at {rate} Hz, {duration} ms");
            check(mono[0] == 0.0125f, $"preserve input at {rate} Hz");
            Array.Clear(mono);
            int length = 1;
            while (length < 2 * rate) length *= 2;
            double windowEnergy = 2 * rate - 1.25 * (rate / 10) - 1;
            double expected = amplitude * amplitude * windowEnergy * length / 4;
            check(Math.Abs(ambient.BandPower(1000) / expected - 1) < 0.0001 && ambient.BandPower(125) < expected * 1e-6,
                $"absolute FFT power, averaging and frequency isolation at {rate} Hz");
        }

        const int inputRate = 48000;
        var tail = new float[16 * inputRate];
        Tone(inputRate, 2000, 0.002).CopyTo(tail, 14 * inputRate);
        var longRoom = AmbientNoise.Learn(tail, inputRate, default);
        check(longRoom.BandPower(1000) > 0 && Math.Abs(longRoom.LevelDb - 10 * Math.Log10(0.002 * 0.002 / 16)) < 0.001,
            "include last window of 16 s phone capture");

        var flat = new OutputSettings();
        var signal = new SweepSignal(250, 4000, -30);
        var clean = signal.CreateOutput(inputRate, 1, flat);
        SweepResult Analyze(float[] recording, AmbientNoise? ambient = null) =>
            signal.Analyze(recording, inputRate, 44100, flat, default, ambient);
        var baseline = Analyze(clean);
        var silence = AmbientNoise.Learn(new float[3 * inputRate], inputRate, default);
        var quiet = Analyze(clean, silence);
        check(baseline.AmbientDb == null && quiet.AmbientDb == silence.LevelDb &&
            double.IsFinite(silence.LevelDb) && silence.LevelDb <= -120, "distinguish missing ambient from digital silence");
        check(quiet.Points.SequenceEqual(baseline.Points) && quiet.LevelDb == baseline.LevelDb &&
            quiet.SignalToNoiseDb == baseline.SignalToNoiseDb, "digital silence leaves a clean sweep unchanged");

        const double hum = 0.0018;
        var learned = AmbientNoise.Learn(Tone(inputRate, 3000, hum), inputRate, default);
        var subtracted = Analyze(clean, learned);
        double expectedCut = 10 * Math.Log10(1 - hum * hum / 0.001 * 1.875 * 6);
        check(subtracted.AmbientDb == learned.LevelDb && subtracted.SignalToNoiseDb is > 24 and < 25,
            "learned background determines SNR with a silent pre-roll and different playback rate");
        check(Math.Abs(At(subtracted, 1000) - At(subtracted, 500) - expectedCut) < 0.01 &&
            Math.Abs(At(subtracted, 2000)) < 0.01 && subtracted.Corrections.Length == 0,
            "subtract linear power in the affected band only");

        var noisy = Tone(inputRate, SweepSignal.DurationMs, hum);
        for (int index = 0; index < noisy.Length; index++) noisy[index] += clean[index];
        var local = Analyze(noisy);
        var both = Analyze(noisy, learned);
        check(Math.Abs(At(both, 1000) - At(local, 1000)) < 0.001 &&
            Math.Abs(both.SignalToNoiseDb - local.SignalToNoiseDb) < 0.001, "same noise is not subtracted twice");
        var quieter = Analyze(noisy, silence);
        check(quieter.Points.SequenceEqual(local.Points) && quieter.SignalToNoiseDb == local.SignalToNoiseDb,
            "quiet profile preserves stronger in-sweep noise rejection");

        var random = new Random(5201);
        const float noisePeak = 0.0006f;
        float Noise() => (2 * random.NextSingle() - 1) * noisePeak;
        var roomNoise = new float[3 * inputRate];
        for (int index = 0; index < roomNoise.Length; index++) roomNoise[index] = Noise();
        var broadband = AmbientNoise.Learn(roomNoise, inputRate, default);
        check(Math.Abs(broadband.LevelDb - 10 * Math.Log10(noisePeak * noisePeak / 3)) < 0.1,
            "broadband RMS level");
        var room = new OutputSettings();
        room.Eq[0] = new(true, 1000, 8, 2);
        var resonant = new SweepSignal(250, 4000, -30).CreateOutput(inputRate, 1, room);
        for (int index = 0; index < resonant.Length; index++) resonant[index] += Noise();
        var corrected = Analyze(resonant, broadband);
        check(At(corrected, 1000) > 5 && corrected.Corrections.Any(band =>
            Math.Abs(band.Frequency - 1000) < 100 && band.GainDb < 0), "retain real peaks above broadband noise");

        var bass = new SweepSignal(25, 200, -30);
        var mains = AmbientNoise.Learn(Tone(inputRate, 3000, 0.006, 50), inputRate, default);
        var bassResult = bass.Analyze(bass.CreateOutput(inputRate, 1, flat), inputRate, inputRate, flat, default, mains);
        check(double.IsNaN(At(bassResult, 50)) && Math.Abs(At(bassResult, 100)) < 0.05 &&
            bassResult.Corrections.Length == 0, "mask hum-dominated bass bands without a spurious EQ cut");

        Reject(() => AmbientNoise.Learn(new float[inputRate * 5 / 2 - 1], inputRate, default), "2.5 秒", "short ambient");
        Reject(() => AmbientNoise.Learn([], 8000, default), "采样率", "invalid ambient rate");
        foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, 0.99f, -1f })
        {
            var samples = new float[3 * inputRate];
            samples[^1] = invalid;
            Reject(() => AmbientNoise.Learn(samples, inputRate, default), "过载", $"invalid last sample {invalid}");
        }
        var differentRate = AmbientNoise.Learn(new float[44100 * 3], 44100, default);
        Reject(() => Analyze(clean, differentRate), "采样率", "relearn on capture rate change");
        Reject(() => Analyze(clean, AmbientNoise.Learn(Tone(inputRate, 3000, 0.02), inputRate, default)),
            "背景噪声", "learned noise too strong");
        Reject(() => Analyze(new float[clean.Length], silence), "静音", "weak sweep");
        var clipped = clean.ToArray();
        clipped[^1] = -1;
        Reject(() => Analyze(clipped, silence), "过载", "clipped sweep");
        var narrow = flat with { LowPass = new(true, 500, 24, FilterType.LinkwitzRiley) };
        Reject(() => signal.Analyze(clean, inputRate, inputRate, narrow, default, learned), "有效扫频频段", "insufficient coverage");
        Cancel(() => AmbientNoise.Learn(tail, inputRate, cancelled), "cancel learning");
        Cancel(() => signal.Analyze(clean, inputRate, inputRate, flat, cancelled, learned), "cancel ambient subtraction");
    }
}
