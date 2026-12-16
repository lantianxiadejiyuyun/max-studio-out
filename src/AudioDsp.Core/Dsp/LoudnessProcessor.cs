namespace AudioDsp.Core;

public sealed class LoudnessProcessor(int sampleRate)
{
    private static readonly float MaxGain = MathF.Pow(10, 9f / 20);
    private readonly float decay = MathF.Exp(-1f / (0.24f * sampleRate));
    private readonly float rise = 1 - MathF.Exp(-1f / (0.06f * sampleRate));
    private readonly float fall = 1 - MathF.Exp(-1f / (0.003f * sampleRate));
    private float envelope;
    private float gain = 1;

    public void Process(Span<float> stereo, bool enabled)
    {
        if (!enabled && gain == 1) return;
        for (int index = 0; index < stereo.Length; index += 2)
        {
            float level = Math.Max(Math.Abs(stereo[index]), Math.Abs(stereo[index + 1]));
            envelope = Math.Max(level, envelope * decay);
            float target = enabled && envelope < 0.5f
                ? Math.Min(MaxGain, MathF.Sqrt(0.5f / Math.Max(envelope, 0.001f))) : 1;
            gain += (target - gain) * (target < gain ? fall : rise);
            if (level * gain > 1) gain = Math.Max(1, 1 / level);
            if (!enabled && gain <= 1.0001f)
            {
                gain = 1;
                envelope = 0;
                return;
            }
            stereo[index] *= gain;
            stereo[index + 1] *= gain;
        }
    }
}
