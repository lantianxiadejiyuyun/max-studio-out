using System.Numerics;

namespace AudioDsp.Audio;

internal sealed class AmbientNoise
{
    private readonly double[] powers;
    internal int SampleRate { get; }
    internal double MeanSquare { get; }
    internal double LevelDb { get; }

    private AmbientNoise(int sampleRate, double meanSquare, double[] powers)
    {
        SampleRate = sampleRate;
        MeanSquare = meanSquare;
        LevelDb = 10 * Math.Log10(Math.Max(1e-14, meanSquare));
        this.powers = powers;
    }

    internal static AmbientNoise Learn(float[] mono, int sampleRate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (sampleRate is < 16000 or > 192000)
            throw new InvalidOperationException("环境底噪采样率应在 16000～192000 Hz 之间。");
        if (mono == null || 2L * mono.Length < 5 * sampleRate)
            throw new InvalidOperationException("环境底噪录音不足 2.5 秒，请重新采集。");

        double mean = 0, squares = 0;
        for (int index = 0; index < mono.Length; index++)
        {
            if ((index & 16383) == 0) token.ThrowIfCancellationRequested();
            float value = mono[index];
            if (!float.IsFinite(value) || Math.Abs(value) >= 0.99f)
                throw new InvalidOperationException("环境底噪录音过载或输入异常，请降低麦克风增益并重新采集。");
            double delta = value - mean;
            mean += delta / (index + 1);
            squares += delta * (value - mean);
        }

        token.ThrowIfCancellationRequested();
        double meanSquare = squares / mono.Length;
        if (meanSquare == 0)
            return new AmbientNoise(sampleRate, 0, []);

        int frames = 2 * sampleRate;
        int remaining = mono.Length - frames;
        int intervals = (int)Math.Ceiling((double)remaining / sampleRate);
        var spectrum = new Complex[SweepSpectrum.Size(sampleRate)];
        var powers = new double[spectrum.Length / 2 + 1];
        try
        {
            for (int section = 0; section <= intervals; section++)
            {
                token.ThrowIfCancellationRequested();
                int offset = (int)((long)section * remaining / intervals);
                SweepSpectrum.Transform(mono.AsSpan(offset, frames), spectrum, token, mean);
                for (int bin = 0; bin < powers.Length; bin++)
                    powers[bin] += SweepSpectrum.Power(spectrum[bin]);
            }
            for (int bin = 0; bin < powers.Length; bin++)
                powers[bin] /= intervals + 1;
            token.ThrowIfCancellationRequested();
            return new AmbientNoise(sampleRate, meanSquare, powers);
        }
        finally { Array.Clear(spectrum); }
    }

    internal double BandPower(double hz)
    {
        if (powers.Length == 0) return 0;
        var (first, last) = SweepSpectrum.Bins(SampleRate, hz);
        double sum = 0;
        for (int bin = first; bin <= last; bin++)
            sum += powers[bin];
        return sum;
    }
}
