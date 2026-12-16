using System.Numerics;
using AudioDsp.Core;

internal static partial class Program
{
    private static void Channels()
    {
        double worst = 0;
        int cases = 0;
        foreach (ChannelMode channel in Enum.GetValues<ChannelMode>())
        foreach (bool invert in new[] { false, true })
        foreach (double gain in new double[] { -60, -6, 0, 12 })
        foreach (float master in new float[] { 0, 0.25f, 1 })
        {
            var route = Flat with { Channel = channel, Invert = invert, GainDb = gain };
            float[] signal = [0.2f, -0.1f, 0, 0.125f, -0.25f, 0, 0.2f, -0.2f, 0, 0];
            var copy = signal.ToArray();
            new DspProcessor(Rate, route).Process(signal, master);
            double signedGain = Math.Pow(10, gain / 20) * (invert ? -1 : 1);
            for (int offset = 0; offset < signal.Length; offset += 2)
            {
                double left = copy[offset], right = copy[offset + 1];
                var pair = channel switch
                {
                    ChannelMode.Left => (left, left),
                    ChannelMode.Right => (right, right),
                    ChannelMode.Mono => ((left + right) / 2, (left + right) / 2),
                    _ => (left, right)
                };
                worst = Math.Max(worst, Math.Abs(signal[offset] - master * signedGain * pair.Item1));
                worst = Math.Max(worst, Math.Abs(signal[offset + 1] - master * signedGain * pair.Item2));
            }
            Check((DspResponse.Evaluate(route, Rate, 125) - signedGain).Magnitude < 1e-10, $"signed EQ-free response {channel}/{gain}");
            cases++;
        }
        Console.WriteLine($"4 channel modes x polarity x 4 route gains x 3 master gains = {cases}, max absolute sample error={worst:G7}");
        Check(worst < 1e-7, "channel mix");
        var dry = new DspProcessor(Rate, Flat);
        dry.Process([], 1);
        float[] contaminated = [float.NaN, 0.25f, -0.25f, float.NegativeInfinity, float.PositiveInfinity, float.NaN];
        dry.Process(contaminated, 1);
        Check(contaminated.SequenceEqual(new float[] { 0, 0.25f, -0.25f, 0, 0, 0 }), "isolate non-finite samples");
        float[] invalid = [1, 1];
        new DspProcessor(Rate, Flat).Process(invalid, float.NaN);
        Check(invalid.All(value => value == 0), "nonfinite gain at startup");
        try { dry.Process(new float[3], 1); Check(false, "odd buffer accepted"); }
        catch (ArgumentException) { Check(true, "odd buffer"); }
        try { DspResponse.Evaluate(Flat, Rate, double.NaN); Check(false, "NaN frequency accepted"); }
        catch (ArgumentOutOfRangeException) { Check(true, "NaN frequency"); }
    }

    private static Complex[] MeasuredTones(OutputSettings route, int rate, double[] tones, bool buffered = false)
    {
        var signal = new float[2 * (rate * 2 + (int)Math.Ceiling(rate * route.DelayMs / 1000))];
        for (int frame = 0; frame < signal.Length / 2; frame++)
        {
            double value = 0;
            foreach (double frequency in tones) value += Math.Sin(Math.Tau * frequency * frame / rate);
            signal[frame * 2] = signal[frame * 2 + 1] = (float)(value / (tones.Length * 2));
        }
        int start = signal.Length / 2 - rate;
        var before = tones.Select(tone => Project(signal, tone, rate, start)).ToArray();
        var processor = new DspProcessor(rate, route, buffered);
        for (int offset = 0; offset < signal.Length; offset += 254)
            processor.Process(signal.AsSpan(offset, Math.Min(254, signal.Length - offset)), 1);
        return tones.Select((tone, index) => Project(signal, tone, rate, start) / before[index]).ToArray();
    }

    private static void Delays()
    {
        Console.WriteLine("DIRECT no additional buffer, including short-delay interpolation below one frame.");
        foreach (int rate in Rates)
        foreach (int milliseconds in new[] { 0, 10, 2000 })
        {
            int lag = milliseconds * rate / 1000;
            int secondPulse = 2 * rate + 151;
            var input = new float[(secondPulse + lag + 100) * 2];
            input[0] = input[secondPulse * 2 + 1] = 1;
            var output = input.ToArray();
            var processor = new DspProcessor(rate, Flat with { DelayMs = milliseconds });
            for (int offset = 0; offset < output.Length; offset += 514)
                processor.Process(output.AsSpan(offset, Math.Min(514, output.Length - offset)), 1);
            Check(output.AsSpan(0, lag * 2).IndexOfAnyExcept(0f) < 0 && output.AsSpan(lag * 2).SequenceEqual(input.AsSpan(0, output.Length - lag * 2)),
                $"exact delay across wrap {rate} {milliseconds}");
        }
        var four = Pulse(Flat with { DelayMs = 4 }, frames: 512);
        int frameIndex = Array.IndexOf(four, 1f) / 2;
        Check(frameIndex == 192 && four.Count(value => value != 0) == 1, "4ms impulse");
        Console.WriteLine($"Integer pulse through ring wrap, both channels, 0/10/2000 ms x 3 rates. 4 ms at 48k => frame {frameIndex}");
        double[] tones = [20, 80, 125, 500, 1000, 10000, 20000];
        double worstComplex = 0, worstLow = 0, worstLong = 0;
        int worstRate = 0;
        double worstSetting = 0, worstTone = 0;
        int count = 0;
        foreach (int rate in Rates)
        foreach (double delay in new[] { 0.01, 0.02, 0.03, 0.05, 0.11, 0.31, 1.01, 4.01, 1999.99 })
        {
            var route = Flat with { DelayMs = delay };
            var measured = MeasuredTones(route, rate, tones);
            double lowFrameError = 0;
            for (int index = 0; index < tones.Length; index++)
            {
                double frequency = tones[index];
                var ideal = Complex.FromPolarCoordinates(1, -Math.Tau * frequency * delay / 1000);
                var prediction = DspResponse.Evaluate(route, rate, frequency);
                worstComplex = Math.Max(worstComplex, (measured[index] - prediction).Magnitude);
                if (frequency <= 500)
                {
                    double residual = Math.Abs((measured[index] / ideal).Phase * rate / (Math.Tau * frequency));
                    if (residual > Math.Max(worstLow, lowFrameError))
                    {
                        worstTone = frequency;
                        worstRate = rate;
                        worstSetting = delay;
                    }
                    lowFrameError = Math.Max(lowFrameError, residual);
                }
                count++;
            }
            worstLow = Math.Max(worstLow, lowFrameError);
            if (delay >= 1) worstLong = Math.Max(worstLong, lowFrameError);
            if (rate == Rate) Console.WriteLine($"48k {delay,7} ms | 20..500 Hz max phase delay error={lowFrameError:G6} frames | 10k={Db(measured[^2]):F5} 20k={Db(measured[^1]):F5} dB");
        }
        Console.WriteLine($"Delay multi-sine {count} points, max complex error vs Evaluate={worstComplex:G7} low-frequency phase error={worstLow:G7} frames, for >=1 ms={worstLong:G7} frames");
        Console.WriteLine($"  DIRECT worst low-frequency case: {worstRate} Hz rate, {worstSetting} ms @ {worstTone} Hz, {worstLow * 1e6 / worstRate:G7} us. Not the buffered render path.");
        Check(worstComplex < 2e-6 && worstLow < 0.1 && worstLong < 0.001, "fractional sine verification");
        double maxChain = 0, maxDb = 0;
        foreach (int rate in Rates)
        {
            var measured = MeasuredTones(FullChain, rate, Probes);
            for (int index = 0; index < Probes.Length; index++)
            {
                var prediction = DspResponse.Evaluate(FullChain, rate, Probes[index]);
                maxChain = Math.Max(maxChain, (measured[index] - prediction).Magnitude);
                if (prediction.Magnitude >= 1e-4) maxDb = Math.Max(maxDb, Math.Abs(Db(measured[index]) - Db(prediction)));
            }
        }
        Console.WriteLine($"14-section bandpass + 6 PEQ included + 4.01 ms + inverted -4 dB | multi-sine vs Evaluate 36 points: complex={maxChain:G7}, dB above -80dB={maxDb:G7}");
        Check(maxChain < 2e-6 && maxDb < 0.01, "composite sine vs Evaluate");
    }
}
