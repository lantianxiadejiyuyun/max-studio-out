using System.Diagnostics;
using System.Numerics;
using AudioDsp.Core;

internal static partial class Program
{
    private static float[] Constant(int frames, float value = 1)
    {
        var data = new float[frames * 2];
        Array.Fill(data, value);
        return data;
    }

    private static double LargestStep(float[] data, float previous)
    {
        double largest = 0;
        for (int offset = 0; offset < data.Length; offset += 2)
        {
            largest = Math.Max(largest, Math.Abs(data[offset] - previous));
            previous = data[offset];
        }
        return largest;
    }

    private static void Transitions()
    {
        var random = new Random(1245);
        var noise = new float[Rate * 6];
        for (int index = 0; index < noise.Length; index++) noise[index] = random.NextSingle() - 0.5f;
        var contiguous = noise.ToArray();
        var fragmented = noise.ToArray();
        var split = new DspProcessor(Rate, FullChain);
        new DspProcessor(Rate, FullChain).Process(contiguous, 0.7f);
        int pieces = 0;
        for (int offset = 0; offset < fragmented.Length;)
        {
            int count = Math.Min(fragmented.Length - offset, 2 * random.Next(1, 600));
            split.Process(fragmented.AsSpan(offset, count), 0.7f);
            pieces++;
            offset += count;
        }
        Check(contiguous.AsSpan().SequenceEqual(fragmented), "random block boundaries and delay line wrap");
        Console.WriteLine($"3 s stereo noise one block vs {pieces} variable blocks: bit-identical={contiguous.AsSpan().SequenceEqual(fragmented)}");
        var off = Flat with
        {
            HighPass = FullChain.HighPass with { Enabled = false },
            LowPass = FullChain.LowPass with { Enabled = false },
            Eq = FullChain.Eq.Select(band => band with { Enabled = false }).ToArray()
        };
        var processor = new DspProcessor(Rate, off);
        var bypass = noise.ToArray();
        processor.Process(bypass, 1);
        Check(bypass.AsSpan().SequenceEqual(noise), "disabled filters transparent");
        var hp = Flat with { HighPass = new(true, 80, 24, FilterType.LinkwitzRiley) };
        processor.Process(Constant(4096), 1);
        processor.Configure(hp);
        var enable = Constant(Rate / 2);
        processor.Process(enable, 1);
        processor.Configure(off);
        var disable = Constant(4096);
        processor.Process(disable, 1);
        double startStep = LargestStep(enable, 1);
        double stopStep = LargestStep(disable, enable[^2]);
        Check(Math.Abs(enable[^2]) < 1e-8 && disable.AsSpan(2 * 959).IndexOfAnyExcept(1f) < 0, "live HP on/off DC");
        Check(startStep < 0.01 && stopStep < 0.01, "no sudden jump in HP transition");
        var ramp = Constant(512);
        processor.Process(ramp, 0);
        var unmute = Constant(512);
        processor.Process(unmute, 1);
        double rampError = 0;
        for (int frame = 0; frame < 512; frame++)
        {
            double target = Math.Min(1, (frame + 1) / 240.0);
            rampError = Math.Max(rampError, Math.Max(Math.Abs(unmute[2 * frame] - target), Math.Abs(ramp[2 * frame] - (1 - target))));
        }
        Check(rampError < 1e-7 && ramp[478] == 0 && unmute[478] == 1, "240 frame master gain ramps");
        processor.Configure(Flat with { Invert = true });
        var inversion = Constant(1200);
        processor.Process(inversion, 1);
        Check(inversion[0] > 0.999 && inversion[958] == 0 && inversion[1918] == -1 && LargestStep(inversion, 1) < 0.0032, "polarity fade");
        Console.WriteLine($"DC HP on/off max step={startStep:G7}/{stopStep:G7}, 240-frame master ramp error={rampError:G7}, polarity at frames 480/960={inversion[958]}/{inversion[1918]}");
        var reference = new DspProcessor(Rate, Flat);
        var changing = new DspProcessor(Rate, Flat);
        var filterOn = Flat with { LowPass = new(true, 1000, 24, FilterType.LinkwitzRiley) };
        var tone = new float[2 * Rate];
        for (int frame = 0; frame < Rate; frame++)
            tone[2 * frame] = tone[2 * frame + 1] = (float)(0.25 * Math.Sin(Math.Tau * 4000 * frame / Rate));
        changing.Process(tone.ToArray(), 1);
        changing.Configure(filterOn);
        var lowPassed = tone.ToArray();
        changing.Process(lowPassed, 1);
        double attenuation = Db(Project(lowPassed, 4000, Rate, Rate / 2) / Project(tone, 4000, Rate, Rate / 2));
        double expected = Db(Prototype(filterOn.LowPass, false, 4000, Rate));
        Check(Math.Abs(attenuation - expected) < 1e-4, "live LP attenuation");
        changing.Configure(off);
        var dry = tone.ToArray();
        changing.Process(dry, 1);
        Check(dry.AsSpan(1920).SequenceEqual(tone.AsSpan(1920)), "LP disabled at end of fade");
        int graphicSlot = GraphicEq.Count / 2;
        double graphicFrequency = GraphicEq.Frequencies[graphicSlot];
        var graphic = Flat with { GraphicEqDb = new double[GraphicEq.Count] };
        graphic.GraphicEqDb[graphicSlot] = 6;
        changing.Configure(graphic);
        var graphicTone = new float[2 * Rate];
        for (int frame = 0; frame < Rate; frame++)
            graphicTone[2 * frame] = graphicTone[2 * frame + 1] =
                (float)(0.25 * Math.Sin(Math.Tau * graphicFrequency * frame / Rate));
        var boosted = graphicTone.ToArray();
        changing.Process(boosted, 1);
        double boost = Db(Project(boosted, graphicFrequency, Rate, Rate / 2) /
            Project(graphicTone, graphicFrequency, Rate, Rate / 2));
        Check(Math.Abs(boost - 6) < 1e-4, "live graphic EQ boost");
        changing.Configure(Flat);
        dry = graphicTone.ToArray();
        changing.Process(dry, 1);
        Check(dry.AsSpan(1920).SequenceEqual(graphicTone.AsSpan(1920)), "graphic EQ returns to exact bypass after fade");
        var varied = new DspProcessor(Rate, Flat);
        varied.Process(tone.ToArray(), 1);
        foreach (var update in new[] { FullChain, hp, Flat with { DelayMs = 4 }, filterOn, FullChain, off })
        {
            varied.Configure(update);
            var partialBlock = noise.AsSpan(0, 254).ToArray();
            varied.Process(partialBlock, 1);
            Check(partialBlock.All(float.IsFinite), "rapid changes finite");
        }
        var settle = noise.ToArray();
        varied.Process(settle, 1);
        Check(settle.AsSpan(3840).SequenceEqual(noise.AsSpan(3840)), "rapid changes settle to last request");
        var delayChange = Flat with { DelayMs = 4.01 };
        reference.Process(tone.ToArray(), 1);
        reference.Configure(delayChange);
        var afterDelay = tone.ToArray();
        reference.Process(afterDelay, 1);
        var phase = Project(afterDelay, 4000, Rate, Rate / 2) / Project(tone, 4000, Rate, Rate / 2);
        Check((phase - DspResponse.Evaluate(delayChange, Rate, 4000)).Magnitude < 1e-6, "live delay settles");
        Console.WriteLine($"4 kHz live LP 1 kHz measured={attenuation:F7} expected={expected:F7} dB. LP-off and queued rapid changes checked for exact bypass.");
    }

    private static void Allocations(bool buffered)
    {
        const int frames = 128, iterations = 112500;
        var processor = new DspProcessor(Rate, FullChain, buffered);
        var input = new float[frames * 2];
        var block = new float[input.Length];
        for (int frame = 0; frame < frames; frame++)
        {
            input[frame * 2] = (float)(0.25 * Math.Sin(Math.Tau * 3 * frame / frames));
            input[frame * 2 + 1] = (float)(0.125 * Math.Cos(Math.Tau * 11 * frame / frames));
        }
        double peak = 0, energy = 0;
        void Render(int blocks)
        {
            for (int pass = 0; pass < blocks; pass++)
            {
                input.AsSpan().CopyTo(block);
                processor.Process(block, 1);
                foreach (float value in block)
                {
                    peak = Math.Max(peak, Math.Abs(value));
                    energy += value * value;
                }
            }
        }
        Complex sum = 0;
        void Evaluate(int times)
        {
            for (int index = 0; index < times; index++)
                sum += DspResponse.Evaluate(FullChain, Rate, 20 + index % 19981, buffered);
        }
        Render(4096);
        Evaluate(4096);
        for (int pass = 0; pass < 128; pass++) processor.Configure(FullChain);
        _ = GC.GetAllocatedBytesForCurrentThread();
        peak = energy = 0;
        var timer = Stopwatch.StartNew();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Render(iterations);
        long processingBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        timer.Stop();
        before = GC.GetAllocatedBytesForCurrentThread();
        Evaluate(50000);
        long responseBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 10000; index++) processor.Configure(FullChain);
        long sameBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var graphic = FullChain with { GraphicEqDb = Enumerable.Repeat(1d, GraphicEq.Count).ToArray() };
        processor.Configure(graphic);
        before = GC.GetAllocatedBytesForCurrentThread();
        Render(128);
        long graphicBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        long fadeBytes = 0;
        for (int index = 0; index < 128; index++)
        {
            processor.Configure(index % 2 == 0 ? Flat : graphic);
            before = GC.GetAllocatedBytesForCurrentThread();
            input.AsSpan().CopyTo(block);
            processor.Process(block, 1);
            fadeBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            Render(8);
        }
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 128; index++) processor.Configure(index % 2 == 0 ? Flat : FullChain);
        long changedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"Release buffered={buffered} thread managed allocation: Process {iterations} x {frames} = {iterations * frames} stereo frames ({iterations * frames / Rate}s signal) {processingBytes} B; elapsed={timer.Elapsed.TotalSeconds:F3}s");
        Console.WriteLine($"Evaluate x50000 {responseBytes} B; unchanged Configure x10000 {sameBytes} B; Process first block of 128 changes {fadeBytes} B; changed Configure x128 {changedBytes} B (outside Process)");
        Console.WriteLine($"44-section Process including graphic EQ fade and steady state {graphicBytes} B");
        Console.WriteLine($"Processed samples through steady and fade windows: peak={peak:G7} energy={energy:G8}");
        Check(double.IsFinite(energy) && energy > 1 && peak is > 0.01 and < 2 && double.IsFinite(sum.Magnitude), "stable non-silent render");
        Check(processingBytes == 0 && fadeBytes == 0 && graphicBytes == 0, "Process allocation");
        Check(responseBytes == 0 && sameBytes == 0, "response and no-op Configure allocation");
    }
}
