using AudioDsp.Core;

internal static partial class Program
{
    private static void TrackChanges()
    {
        static double MaxStep(float[] stereo)
        {
            double largest = 0;
            for (int index = 2; index < stereo.Length; index += 2)
                largest = Math.Max(largest, Math.Abs(stereo[index] - stereo[index - 2]));
            return largest;
        }
        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            foreach (int gap in new[] { 0, rate / 1000, rate / 60, rate / 5 })
            {
                var guard = new TransitionGuard(rate);
                int cut = rate / 10 + 183;
                var stereo = new float[2 * (2 * cut + gap)];
                for (int frame = 0; frame < stereo.Length / 2; frame++)
                {
                    var sample = frame < cut ? 0.8f : frame >= cut + gap ? -0.8f : 0f;
                    stereo[2 * frame] = sample;
                    stereo[2 * frame + 1] = -sample * 0.5f;
                }
                var whole = stereo.ToArray();
                new TransitionGuard(rate).Process(whole);
                double original = MaxStep(stereo);
                int offset = 0;
                var random = new Random(8987);
                while (offset < stereo.Length)
                {
                    int count = Math.Min(random.Next(1, 333) * 2, stereo.Length - offset);
                    guard.Process(stereo.AsSpan(offset, count));
                    offset += count;
                }
                double protectedJump = MaxStep(stereo);
                Console.WriteLine($"Track switch rate={rate} gap={gap} jump={original:F6} -> {protectedJump:F6} cuts={guard.SmoothedCuts}");
                Check(stereo.SequenceEqual(whole), "history across nonuniform capture packets");
                Check(protectedJump < 0.03 && stereo[^2] == -0.8f && stereo[^1] == 0.4f, "cross-song jump");
                if (gap == 0) Check(guard.SmoothedCuts == 1, "hard transition counted");
            }
            var guardWithFlag = new TransitionGuard(rate);
            float[] packet = Enumerable.Repeat(0.7f, rate / 5).ToArray();
            guardWithFlag.Process(packet);
            Array.Fill(packet, -0.65f);
            guardWithFlag.Process(packet, true);
            Check(MaxStep(packet) < 0.009 && packet[0] == 0.7f && packet[^1] == -0.65f &&
                  guardWithFlag.Discontinuities == 1, "WASAPI discontinuity");
            foreach (double hz in new double[] { 20, 47, 440, 3000, 10000, 20000 })
            {
                var guard = new TransitionGuard(rate);
                var samples = new float[rate / 5 * 2];
                for (int count = 0; count < samples.Length / 2; count++)
                {
                    samples[count * 2] = (float)(0.8 * Math.Sin(Math.Tau * hz * count / rate));
                    samples[count * 2 + 1] = -samples[count * 2];
                }
                var clean = samples.ToArray();
                guard.Process(samples);
                int delay = guard.LatencyFrames * 2;
                Check(samples.AsSpan(delay * 3).SequenceEqual(clean.AsSpan(delay * 2, samples.Length - 3 * delay)) &&
                    guard.SmoothedCuts == 0, $"continuous waveform {rate}/{hz}");
            }
            foreach (int outputRate in new[] { 44100, 48000, 96000 })
            {
                var guard = new TransitionGuard(rate);
                var buffer = new DriftBuffer(rate, outputRate);
                var block = new float[rate / 50];
                var output = new float[outputRate / 50];
                float previous = 0;
                double maxStep = 0;
                for (int packetIndex = 0; packetIndex < 128; packetIndex++)
                {
                    Array.Fill(block, (packetIndex % 24) switch { < 10 => .8f, < 18 => -.8f, _ => 0 });
                    guard.Process(block);
                    buffer.Write(block);
                    buffer.Read(output);
                    for (int frame = 0; frame < output.Length; frame += 2)
                    {
                        maxStep = Math.Max(maxStep, Math.Abs(output[frame] - previous));
                        previous = output[frame];
                    }
                }
                Check(maxStep < 0.031 && buffer.Underruns == 0 && buffer.Overruns == 0, $"resampling {rate}/{outputRate} jump={maxStep}");
            }
            var continuous = new TransitionGuard(rate);
            var input = new float[rate / 50];
            continuous.Process(input);
            long initial = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < 1000; index++)
            {
                Array.Fill(input, index % 3 == 0 ? 0 : index % 3 == 1 ? .8f : -.8f);
                continuous.Process(input);
            }
            Check(GC.GetAllocatedBytesForCurrentThread() == initial, "allocation-free transition guard");
        }
    }
}
