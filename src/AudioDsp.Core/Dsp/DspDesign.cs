using System.Numerics;

namespace AudioDsp.Core;

internal readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2)
{
    public Complex Evaluate(Complex unitDelay)
    {
        var numerator = B0 + unitDelay * (B1 + unitDelay * B2);
        var denominator = 1 + unitDelay * (A1 + unitDelay * A2);
        return numerator / denominator;
    }
}

internal static class DspDesign
{
    private const int EqBands = 6;
    private const double MaxFrequencyRatio = 0.499;
    public const int MaxSections = 4 + 4 + EqBands + GraphicEq.Count;
    public const int MaxDelaySeconds = 2;
    public const int MaxDelayTaps = 80;
    public const double PlaybackLookaheadMs = 1;

    public static double SignedGain(OutputSettings settings)
    {
        double decibels = double.IsFinite(settings.GainDb) ? Math.Clamp(settings.GainDb, -60, 12) : 0;
        return (settings.Invert ? -1 : 1) * Math.Pow(10, decibels / 20);
    }

    public static double DelayFrames(OutputSettings settings, int sampleRate, bool buffered)
    {
        double milliseconds = double.IsFinite(settings.DelayMs) ? Math.Clamp(settings.DelayMs, 0, MaxDelaySeconds * 1000) : 0;
        double frames = (milliseconds + (buffered ? PlaybackLookaheadMs : 0)) * sampleRate / 1000;
        return Math.Abs(frames - Math.Round(frames)) < 1e-9 ? Math.Round(frames) : frames;
    }

    public static int DesignDelay(double frames, Span<double> taps, out int firstLag)
    {
        int whole = (int)frames;
        double fraction = frames - whole;
        firstLag = whole;
        if (fraction == 0)
        {
            taps[0] = 1;
            return 1;
        }

        if (whole == 0)
        {
            taps[0] = 1 - fraction;
            taps[1] = fraction;
            return 2;
        }

        int radius = Math.Min(whole + 1, MaxDelayTaps / 2);
        firstLag = whole + 1 - radius;
        int count = 2 * radius;
        double sum = 0;
        for (int index = 0; index < count; index++)
        {
            double angle = Math.PI * (index + firstLag - frames);
            double window = 0.42 + 0.5 * Math.Cos(angle / radius) + 0.08 * Math.Cos(2 * angle / radius);
            taps[index] = window * Math.Sin(angle) / angle;
            sum += taps[index];
        }

        for (int index = 0; index < count; index++)
            taps[index] /= sum;
        return count;
    }

    public static int DesignFilters(OutputSettings settings, int sampleRate, Span<Biquad> sections)
    {
        int count = AddCrossover(settings.HighPass, true, sampleRate, sections);
        count += AddCrossover(settings.LowPass, false, sampleRate, sections[count..]);
        ReadOnlySpan<EqBand> bands = settings.Eq;
        for (int index = 0; index < Math.Min(bands.Length, EqBands); index++)
        {
            var band = bands[index];
            if (band is not { Enabled: true } || band.GainDb == 0 || !double.IsFinite(band.GainDb)
                || !double.IsFinite(band.Q) || !double.IsFinite(band.Frequency))
                continue;

            sections[count++] = Peak(band.Frequency, Math.Clamp(band.GainDb, -18, 18),
                Math.Clamp(band.Q, 0.1, 20), sampleRate);
        }

        if (settings.GraphicEqDb is not { Length: GraphicEq.Count } gains)
            return count;
        var frequencies = GraphicEq.Frequencies;
        for (int index = 0; index < gains.Length; index++)
        {
            if (frequencies[index] > MaxFrequencyRatio * sampleRate)
                break;
            double gain = gains[index];
            if (gain == 0 || !double.IsFinite(gain))
                continue;
            sections[count++] = Peak(frequencies[index], Math.Clamp(gain, -GraphicEq.LimitDb, GraphicEq.LimitDb),
                GraphicEq.Quality, sampleRate);
        }
        return count;
    }

    private static Biquad Peak(double frequency, double gainDb, double quality, int sampleRate)
    {
        double tangent = Prewarp(frequency, sampleRate);
        double square = tangent * tangent;
        double width = tangent / quality;
        double amplitude = Math.Pow(10, gainDb / 40);
        double scale = 1 / (1 + width / amplitude + square);
        double middle = 2 * (square - 1) * scale;
        return new Biquad(
            (1 + width * amplitude + square) * scale, middle,
            (1 - width * amplitude + square) * scale, middle,
            (1 - width / amplitude + square) * scale);
    }

    private static double Prewarp(double frequency, int sampleRate)
    {
        double cutoff = Math.Min(Math.Clamp(frequency, 20, 20000), MaxFrequencyRatio * sampleRate);
        return Math.Tan(Math.PI * cutoff / sampleRate);
    }

    private static int AddCrossover(FilterSpec? filter, bool highPass, int sampleRate, Span<Biquad> sections)
    {
        if (filter is not { Enabled: true } || !double.IsFinite(filter.Frequency))
            return 0;

        bool linkwitzRiley = filter.Type == FilterType.LinkwitzRiley;
        int slope = filter.Slope switch
        {
            12 or 24 or 36 or 48 => filter.Slope,
            6 or 18 when !linkwitzRiley => filter.Slope,
            _ => 24
        };
        int order = slope / (linkwitzRiley ? 12 : 6);
        double tangent = Prewarp(filter.Frequency, sampleRate);
        double square = tangent * tangent;
        int count = 0;
        if ((order & 1) != 0)
        {
            double scale = 1 / (1 + tangent);
            double leading = highPass ? scale : tangent * scale;
            sections[count++] = new Biquad(leading, highPass ? -leading : leading, 0, (tangent - 1) * scale, 0);
        }

        for (int pair = order / 2 - 1; pair >= 0; pair--)
        {
            double damping = 2 * Math.Sin(Math.PI * (2 * pair + 1) / (2 * order));
            double scale = 1 / (1 + damping * tangent + square);
            double leading = highPass ? scale : square * scale;
            sections[count++] = new Biquad(
                leading, (highPass ? -2 : 2) * leading, leading,
                2 * (square - 1) * scale, (1 - damping * tangent + square) * scale);
        }

        if (!linkwitzRiley)
            return count;
        sections[..count].CopyTo(sections[count..]);
        return count * 2;
    }
}
