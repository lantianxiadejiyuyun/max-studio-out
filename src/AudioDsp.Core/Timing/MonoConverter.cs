namespace AudioDsp.Core;

public sealed class MonoConverter
{
    private readonly int inputRate;
    private readonly SincResampler? resampler;
    private readonly float[] scratch;
    private long written;
    private long position;
    private int phase;

    public int Rate { get; }

    public MonoConverter(int sampleRate)
    {
        if (sampleRate is < 16000 or > 96000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        inputRate = sampleRate;
        Rate = EngineSettings.StreamRate(inputRate);
        if (Rate != inputRate) resampler = new SincResampler(inputRate, Rate);
        scratch = new float[inputRate / 2];
    }

    public int Convert(ReadOnlySpan<float> mono, Span<float> stereo, bool gap = false)
    {
        if (mono.Length > scratch.Length / 2 || stereo.Length / 2 < ((long)mono.Length * Rate + inputRate - 1) / inputRate)
            throw new ArgumentException("请使用不超过 250 ms 的单声道数据块和足够的双声道缓冲。");
        var expanded = (resampler == null ? stereo : scratch.AsSpan())[..(mono.Length * 2)];
        for (int index = 0; index < mono.Length; index++)
        {
            float sample = float.IsFinite(mono[index]) ? Math.Clamp(mono[index], -1, 1) : 0;
            expanded[2 * index] = expanded[2 * index + 1] = sample;
        }
        if (resampler == null) return expanded.Length;
        if (gap)
        {
            position = written;
            phase = 0;
            resampler.ClearHistory(position);
        }
        resampler.Write(written, expanded);
        written += mono.Length;
        int count = 0;
        while (position < written - resampler.LookAhead)
        {
            float sample = resampler.Sample(position, (double)phase / Rate).X;
            stereo[count++] = sample;
            stereo[count++] = sample;
            phase += inputRate;
            position += phase / Rate;
            phase %= Rate;
        }
        return count;
    }
}
