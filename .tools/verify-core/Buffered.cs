using System.Numerics;
using AudioDsp.Core;

internal static partial class Program
{
    private static double PhaseErrorFrames(Complex measured, double frequency, double delayMs, int rate)
    {
        var correction = Complex.FromPolarCoordinates(1, Math.Tau * frequency * delayMs / 1000);
        return -(measured * correction).Phase * rate / (Math.Tau * frequency);
    }

    private static void BufferedTones()
    {
        double[] tones = [20, 80, 125, 500, 1000, 5000, 10000, 15000, 18000, 19000, 19500, 20000];
        double[] delays = [0.01, 0.02, 0.03, 0.05, 0.11, 0.31, 1.01, 4, 4.01, 6.25, 1999.99, 2000];
        var zeroByRate = new Dictionary<int, Complex[]>();
        var shortByRate = new Dictionary<int, Complex[]>();
        Console.WriteLine("BUFFERED multi-sine | absolute dB vs input, relative dB and delay vs measured buffered 0 ms, phase residual vs exact target");
        foreach (int rate in Rates)
        {
            var zero = MeasuredTones(Flat, rate, tones, buffered: true);
            zeroByRate[rate] = zero;
            double baseError = 0, maxRelative = 0, maxComplex = 0, maxLow = 0, maxGain = 0;
            for (int index = 0; index < tones.Length; index++)
            {
                baseError = Math.Max(baseError, Math.Abs(PhaseErrorFrames(zero[index], tones[index], 1, rate)));
                maxComplex = Math.Max(maxComplex, (zero[index] - DspResponse.Evaluate(Flat, rate, tones[index], buffered: true)).Magnitude);
            }
            foreach (double delay in delays)
            {
                var route = Flat with { DelayMs = delay };
                var measured = MeasuredTones(route, rate, tones, buffered: true);
                double maxShort = 0;
                for (int index = 0; index < tones.Length; index++)
                {
                    double frequency = tones[index];
                    var relative = measured[index] / zero[index];
                    var predicted = DspResponse.Evaluate(route, rate, frequency, buffered: true);
                    double error = PhaseErrorFrames(relative, frequency, delay, rate);
                    maxShort = Math.Max(maxShort, Math.Abs(error));
                    maxGain = Math.Max(maxGain, Math.Abs(Db(relative)));
                    maxComplex = Math.Max(maxComplex, (measured[index] - predicted).Magnitude);
                    if (frequency <= 500) maxLow = Math.Max(maxLow, Math.Abs(error));
                    if (delay == 0.01 && frequency is 10000 or 20000)
                    {
                        Console.WriteLine($"  {rate} Hz 0.01 ms @ {frequency} Hz: raw={Db(measured[index]):F9} dB relative={Db(relative):F9} dB UI={Db(predicted):F9} dB relativeFrames={delay * rate / 1000 + error:F10} error={error:G7} frames");
                        Check(Math.Abs(Db(measured[index])) < 0.01 && Math.Abs(Db(relative)) < 0.01, $"0.01ms treble {rate} {frequency}");
                    }
                }
                if (delay == 0.01)
                {
                    shortByRate[rate] = measured;
                    Console.WriteLine($"  {rate} Hz 0.01 ms target={delay * rate / 1000:F3} frames, 12 tones max delay error={maxShort:G8} frames ({maxShort * 1e6 / rate:G7} us)");
                }
                maxRelative = Math.Max(maxRelative, maxShort);
            }
            Console.WriteLine($"  {rate} Hz base={rate / 1000.0:F1} frames max base error={baseError:G7}; {delays.Length} delays x {tones.Length} tones peak relative delay error={maxRelative:G8} frames ({maxRelative * 1e6 / rate:G7} us), <=500Hz={maxLow:G7} frames, relative gain={maxGain:G7} dB, vs Evaluate complex={maxComplex:G7}");
            Check(baseError < 0.001 && maxRelative < 0.001 && maxGain < 0.01 && maxComplex < 2e-6, $"buffered sine delay {rate}");
            var chain = FullChain with { DelayMs = 0.01 };
            var measuredChain = MeasuredTones(chain, rate, Probes, buffered: true);
            double maxChain = Probes.Select((frequency, index) =>
                (measuredChain[index] - DspResponse.Evaluate(chain, rate, frequency, buffered: true)).Magnitude).Max();
            Console.WriteLine($"  {rate} Hz 14 sections + 0.01 ms + polarity/gain: sine vs buffered Evaluate max complex={maxChain:G7}");
            Check(maxChain < 2e-6, $"buffered composite sine {rate}");
        }
        double maxCrossRateUs = 0;
        foreach (int source in Rates)
        foreach (int target in Rates.Where(rate => rate != source))
        for (int index = 0; index < tones.Length; index++)
        {
            var relative = shortByRate[target][index] / zeroByRate[source][index];
            double residual = PhaseErrorFrames(relative, tones[index], 0.01, target);
            maxCrossRateUs = Math.Max(maxCrossRateUs, Math.Abs(residual) * 1e6 / target);
        }
        Console.WriteLine($"  6 ordered mixed-rate pairs x {tones.Length} tones 0.01 ms vs 0 ms, worst DSP-only delay error={maxCrossRateUs:G8} us");
        Check(maxCrossRateUs < 0.025, "mixed-rate differential phase");
    }

    private static double Center(float[] pulse)
    {
        double sum = 0, moment = 0;
        for (int frame = 0; frame < pulse.Length / 2; frame++)
        {
            double sample = pulse[frame * 2];
            sum += sample;
            moment += frame * sample;
        }
        return moment / sum;
    }

    private static void FractionalGrid()
    {
        double[] frequencies = [20, 80, .. Enumerable.Range(1, 200).Select(index => 100.0 * index)];
        int total = 0;
        foreach (int rate in Rates)
        {
            int cycle = 1;
            while (cycle * rate % 100000 != 0) cycle++;
            var processor = new DspProcessor(rate, Flat, buffered: true);
            var settle = new float[2 * (rate / 50 + 1)];
            var pulse = new float[2 * (rate / 80 + 100)];
            var reference = Pulse(Flat, rate, pulse.Length / 2, buffered: true);
            var spectrum = frequencies.Select(frequency => Project(reference, frequency, rate)).ToArray();
            double baseCenter = Center(reference);
            double maxRelative = 0, maxComplex = 0, maxGain = 0, maxRaw = 0, maxCenter = 0;
            double worstSetting = 0, worstFrequency = 0;
            int maxSupport = 0;
            bool silentRight = true;
            for (int step = 0; step < cycle; step++)
            {
                double delay = step / 100.0;
                var route = Flat with { DelayMs = delay };
                processor.Configure(route);
                Array.Clear(settle);
                processor.Process(settle, 1);
                Array.Clear(pulse);
                pulse[0] = 1;
                processor.Process(pulse, 1);
                int support = 0;
                for (int offset = 0; offset < pulse.Length; offset += 2)
                {
                    if (pulse[offset] != 0) support++;
                    silentRight &= pulse[offset + 1] == 0;
                }
                maxSupport = Math.Max(maxSupport, support);
                maxCenter = Math.Max(maxCenter, Math.Abs(Center(pulse) - baseCenter - delay * rate / 1000));
                for (int index = 0; index < frequencies.Length; index++)
                {
                    double frequency = frequencies[index];
                    var measured = Project(pulse, frequency, rate);
                    var relative = measured / spectrum[index];
                    var prediction = DspResponse.Evaluate(route, rate, frequency, buffered: true);
                    double residual = Math.Abs(PhaseErrorFrames(relative, frequency, delay, rate));
                    if (residual > maxRelative)
                    {
                        worstSetting = delay;
                        worstFrequency = frequency;
                    }
                    maxRelative = Math.Max(maxRelative, residual);
                    maxComplex = Math.Max(maxComplex, (measured - prediction).Magnitude);
                    maxGain = Math.Max(maxGain, Math.Abs(Db(relative)));
                    maxRaw = Math.Max(maxRaw, Math.Abs(Db(measured)));
                }
            }
            total += cycle * frequencies.Length;
            Console.WriteLine($"  buffered {rate} Hz: {cycle} distinct fractions via Configure x {frequencies.Length} frequencies, base centroid={baseCenter:F9} frames, max nonzero taps={maxSupport}");
            Console.WriteLine($"    max phase delay error={maxRelative:G8} frames ({maxRelative * 1e9 / rate:G7} ns) @ {worstSetting:F2}ms {worstFrequency}Hz; max relative centroid error={maxCenter:G7} frames; max raw/relative deviation={maxRaw:G7}/{maxGain:G7} dB; vs Evaluate complex={maxComplex:G7}");
            Check(maxSupport == 80 && silentRight && Math.Abs(baseCenter - rate / 1000.0) < 1e-4, $"pulse support and baseline {rate}");
            Check(maxCenter < 0.001 && maxRelative < 0.001 && maxComplex < 2e-6, $"fractional grid timing {rate}");
            Check(maxGain < 0.01 && maxRaw < 0.01, $"fractional grid gain {rate}");
        }
        Console.WriteLine($"  {total} measured impulse-frequency combinations. 0.01ms steps over one complete fractional cycle per rate, 20/80/100..20000 Hz in 100 Hz increments.");
    }

    private static void BufferedWrap()
    {
        foreach (int rate in Rates)
        foreach (double delay in new[] { 1999.99, 2000 })
        {
            int second = rate * 2 + 407;
            int length = second + rate * 2 + 300;
            var rendered = new float[2 * length];
            rendered[0] = 1;
            rendered[second * 2 + 1] = 1;
            var processor = new DspProcessor(rate, Flat with { DelayMs = delay }, buffered: true);
            for (int offset = 0; offset < rendered.Length; offset += 358)
                processor.Process(rendered.AsSpan(offset, Math.Min(358, rendered.Length - offset)), 1);
            double expected = (delay + 1) * rate / 1000;
            double error = Math.Abs(Center(rendered) - expected);
            bool identical = true;
            for (int frame = 0; frame < length; frame++)
                identical &= rendered[frame * 2 + 1] == (frame < second ? 0 : rendered[(frame - second) * 2]);
            Check(error < 0.0001 && identical, $"buffered wrap {rate}/{delay}");
            Console.WriteLine($"  {rate} Hz delay={delay} ms plus 1 ms, centroid error={error:G6} frames, matching pulse after wrap={identical}");
        }
    }
}
