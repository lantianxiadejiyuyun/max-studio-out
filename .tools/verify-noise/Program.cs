using System.Diagnostics;
using AudioDsp.Audio;
using AudioDsp.Core;

internal static class Program
{
    private static int checks;

    private static void Check(bool success, string name)
    {
        if (!success) throw new InvalidOperationException($"FAIL {name}");
        checks++;
    }

    private static float[] Noise(int rate, int seed, bool hum = false)
    {
        var random = new Random(seed);
        var samples = new float[rate * 6];
        for (int frame = 0; frame < samples.Length / 2; frame++)
        {
            double tone = hum ? 0.009 * Math.Sin(Math.Tau * 60 * frame / rate) : 0;
            samples[2 * frame] = (float)(tone + (random.NextDouble() - 0.5) * 0.012);
            samples[2 * frame + 1] = (float)(-tone + (random.NextDouble() - 0.5) * 0.012);
        }
        return samples;
    }

    private static double Power(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (double value in samples) sum += value * value;
        return sum / samples.Length;
    }

    private static float[] Apply(float[] source, NoiseSettings settings, bool chunks = true)
    {
        var reducer = new NoiseReducer(settings.Profile.SampleRate);
        var output = (float[])source.Clone();
        if (!chunks) reducer.Process(output, settings);
        else
        {
            var random = new Random(321);
            for (int start = 0; start < output.Length;)
            {
                int count = Math.Min(random.Next(1, 1700) * 2, output.Length - start);
                reducer.Process(output.AsSpan(start, count), settings);
                start += count;
            }
        }
        return output;
    }

    private static void RunRate(int rate)
    {
        int size = NoiseReducer.Size(rate);
        Check(size == (rate == 96000 ? 2048 : 1024), "window");
        var learn = Noise(rate, 100);
        var profile = NoiseReducer.Learn(learn, "synthetic", true, rate, default);
        var settings = new NoiseSettings(profile);
        Check(profile.InputId == "synthetic" && profile.Loopback && profile.SampleRate == rate, "input");
        Check(profile.Powers.Length == size / 2 + 1 && profile.Powers.All(value => value >= 0 && double.IsFinite(value)), "spectrum");
        Check(Math.Abs(profile.LevelDb - 10 * Math.Log10(Power(learn))) < 1e-8, "dBFS");
        Check(Math.Abs(10 * Math.Log10(profile.Powers.Sum()) - profile.LevelDb) < 0.5, "Parseval normalization");
        Routing.Validate(new EngineSettings { Noise = settings, Loopback = true, InputId = "synthetic", Outputs = [new()] });
        var source = Noise(rate, 101);
        var filtered = Apply(source, settings);
        Check(filtered.AsSpan().SequenceEqual(Apply(source, settings, false)), "chunk independence");
        double Attenuation(float[] wet) => 10 * Math.Log10(Power(source.AsSpan(rate * 2)) / Power(wet.AsSpan(rate * 2)));
        double shallow = Attenuation(Apply(source, settings with { ReductionDb = 3 }));
        double medium = Attenuation(filtered);
        double deep = Attenuation(Apply(source, settings with { ReductionDb = 24 }));
        Console.WriteLine($"{rate} Hz  N={size}  bins={profile.Powers.Length}  RMS={profile.LevelDb:F2} dBFS  white 3/12/24={shallow:F2}/{medium:F2}/{deep:F2} dB");
        Check(shallow is > 2.5 and < 3.1 && medium is > 10 and < 12.1 && deep is > 18 and < 24.1, "strength");
        Check(Math.Abs(Attenuation(Apply(source, settings with { ReductionDb = 0 })) - shallow) < 1e-6, "lower clamp");
        Check(Math.Abs(Attenuation(Apply(source, settings with { ReductionDb = 99 })) - deep) < 1e-6, "upper clamp");

        var humProfile = NoiseReducer.Learn(Noise(rate, 200, true), "hum", false, rate, default);
        var hum = Noise(rate, 201, true);
        var humWet = Apply(hum, new NoiseSettings(humProfile));
        double humDb = 10 * Math.Log10(Power(hum.AsSpan(rate * 2)) / Power(humWet.AsSpan(rate * 2)));
        Check(humDb is > 10 and < 12.1, "hum");
        var signal = (float[])source.Clone();
        for (int frame = 0; frame < signal.Length / 2; frame++)
        {
            signal[frame * 2] += (float)(0.12 * Math.Sin(Math.Tau * 997 * frame / rate));
            signal[frame * 2 + 1] = -0.5f * signal[frame * 2];
        }
        var result = Apply(signal, settings);
        double correlation = 0, reference = 0, error = 0, stereoError = 0;
        for (int frame = rate; frame < rate * 3; frame++)
        {
            double tone = 0.12 * Math.Sin(Math.Tau * 997 * (frame - size) / rate);
            double difference = result[frame * 2] - tone;
            error += difference * difference;
            correlation += result[frame * 2] * tone;
            reference += tone * tone;
            stereoError = Math.Max(stereoError, Math.Abs(result[frame * 2 + 1] + result[frame * 2] * 0.5));
        }
        double toneDb = 20 * Math.Log10(correlation / reference);
        double improvement = 10 * Math.Log10(Power(source.AsSpan(rate * 2)) * rate * 2 / error);
        Console.WriteLine($"  60 Hz hum+noise={humDb:F2} dB  997 Hz change={toneDb:F4} dB  SNR improvement={improvement:F2} dB  image error={stereoError:E2}");
        Check(Math.Abs(toneDb) < 0.1 && improvement > 6 && stereoError < 1e-6, "tone and image");
        var impulse = new float[rate * 2];
        impulse[rate] = 0.6f;
        var peak = Apply(impulse, settings);
        Check(Array.IndexOf(peak, peak.Max()) == rate + 2 * size, "latency");
        Check(peak.Where((sample, index) => index % 2 == 1).All(value => Math.Abs(value) < 1e-6), "no crosstalk");
        Check(Apply(new float[rate * 2], settings).All(value => value == 0), "silent input");
        CheckBypass(settings, source);
        CheckSwitch(settings);
        CheckRealtime(settings, source);
    }

    private static void CheckBypass(NoiseSettings settings, float[] source)
    {
        var profile = settings.Profile;
        var reducer = new NoiseReducer(profile.SampleRate);
        var powers = (double[])profile.Powers.Clone();
        powers[^1] = double.NaN;
        NoiseSettings?[] cases = [
            null, settings with { Enabled = false }, new(profile with { SampleRate = 32000 }),
            new(profile with { Powers = [1] }), new(profile with { Powers = powers }),
            new(profile with { Powers = new double[powers.Length] }), new(profile with { LevelDb = double.NaN })
        ];
        foreach (var disabled in cases)
        {
            var dry = (float[])source.Clone();
            reducer.Process(dry, disabled);
            Check(dry.AsSpan().SequenceEqual(source), "dry bypass");
        }
        var corrupted = (float[])source.Clone();
        corrupted[0] = float.NaN;
        corrupted[123] = float.NegativeInfinity;
        corrupted[4000] = float.MaxValue;
        reducer.Process(corrupted, settings);
        Check(corrupted.All(value => float.IsFinite(value) && Math.Abs(value) <= 1), "invalid samples");
    }

    private static void CheckSwitch(NoiseSettings settings)
    {
        int rate = settings.Profile.SampleRate;
        int size = NoiseReducer.Size(rate);
        var reducer = new NoiseReducer(rate);
        var audio = new float[rate * 2];
        for (int frame = 0; frame < rate; frame++)
            audio[frame * 2] = audio[frame * 2 + 1] = (float)(0.3 * Math.Sin(Math.Tau * 73 * frame / rate));
        var dry = (float[])audio.Clone();
        int start = 4 * size + 26, stop = rate + 74;
        reducer.Process(audio.AsSpan(0, start), null);
        reducer.Process(audio.AsSpan(start, stop - start), settings);
        reducer.Process(audio.AsSpan(stop), settings with { Enabled = false });
        Check(audio.AsSpan(stop + size).SequenceEqual(dry.AsSpan(stop + size)), "bypass after fade");
        double jump = 0;
        for (int index = 2; index < audio.Length; index += 2)
            jump = Math.Max(jump, Math.Abs(audio[index] - audio[index - 2]));
        Console.WriteLine($"  latency={size} frames ({1000.0 * size / rate:F2} ms)  fade={size / 2} frames  switch max step={jump:F6}");
        Check(jump < 0.007, "smooth on/off");
        var silence = new float[rate];
        reducer.Process(silence, settings);
        Check(silence.All(value => value == 0), "no stale tail");
    }

    private static void CheckRealtime(NoiseSettings settings, float[] source)
    {
        int rate = settings.Profile.SampleRate;
        var reducer = new NoiseReducer(rate);
        var alternate = new NoiseSettings(settings.Profile with { Powers = (double[])settings.Profile.Powers.Clone() }, true, 24);
        var off = settings with { Enabled = false };
        var scratch = new float[rate / 50];
        void Cycle(int blocks, bool toggle)
        {
            for (int block = 0; block < blocks; block++)
            {
                source.AsSpan(block % 200 * scratch.Length, scratch.Length).CopyTo(scratch);
                reducer.Process(scratch, toggle ? (block % 12) switch { 0 or 1 => off, 2 => null, 3 or 4 => alternate, _ => settings } : settings);
            }
        }
        Cycle(120, true);
        Cycle(150, false);
        long start = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Cycle(500, false);
        long active = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = Stopwatch.GetElapsedTime(start);
        before = GC.GetAllocatedBytesForCurrentThread();
        Cycle(300, true);
        long switching = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"  Process 5 s audio in {elapsed.TotalMilliseconds:F1} ms  allocations active/switch={active}/{switching} B");
        Check(active == 0 && switching == 0, "steady and toggled allocations");
    }

    private static void InvalidLearning()
    {
        const int rate = 48000;
        var cases = new Dictionary<string, float[]>
        {
            ["silence"] = new float[rate * 6], ["short"] = new float[rate],
            ["odd"] = new float[rate * 6 + 1], ["DC"] = Enumerable.Repeat(0.002f, rate * 6).ToArray(),
            ["NaN"] = Noise(rate, 80), ["infinity"] = Noise(rate, 81), ["overload"] = Noise(rate, 82),
            ["dropout"] = Noise(rate, 83), ["melody"] = new float[rate * 6],
            ["chord"] = new float[rate * 6], ["impulse"] = Noise(rate, 84)
        };
        cases["NaN"][123] = float.NaN;
        cases["infinity"][^1] = float.PositiveInfinity;
        cases["overload"][^2] = -1;
        cases["impulse"][2000] = 0.3f;
        cases["dropout"].AsSpan(rate, rate).Clear();
        for (int frame = 0; frame < rate * 3; frame++)
        {
            double time = Math.Tau * frame / rate;
            double note = 330 + frame / (rate / 4) % 4 * 110;
            float melody = (float)(0.02 * Math.Sin(time * note));
            float chord = (float)(0.01 * (Math.Sin(time * 440) + Math.Sin(time * 660) + Math.Sin(time * 880)));
            cases["melody"][frame * 2] = cases["melody"][frame * 2 + 1] = melody;
            cases["chord"][frame * 2] = cases["chord"][frame * 2 + 1] = chord;
        }
        foreach (var (name, samples) in cases)
        {
            bool rejected = false;
            try { NoiseReducer.Learn(samples, "bad", false, rate, default); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, name);
        }
        bool cancelled = false;
        try { NoiseReducer.Learn(Noise(rate, 70), "cancel", true, rate, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancel");
        Console.WriteLine($"Rejected {cases.Count} cases: {string.Join(", ", cases.Keys)}. Cancellation OK.");
    }

    private static void Main()
    {
        InvalidLearning();
        foreach (int rate in new[] { 44100, 48000, 96000 }) RunRate(rate);
        Console.WriteLine($"PASS {checks} checks");
    }
}
