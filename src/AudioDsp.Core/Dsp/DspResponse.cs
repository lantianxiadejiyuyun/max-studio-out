using System.Numerics;

namespace AudioDsp.Core;

public static class DspResponse
{
    public static Complex Evaluate(OutputSettings settings, int sampleRate, double frequency, bool buffered = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (!double.IsFinite(frequency))
            throw new ArgumentOutOfRangeException(nameof(frequency));

        double angle = -2 * Math.PI * frequency / sampleRate;
        var unitDelay = Complex.FromPolarCoordinates(1, angle);
        Span<double> taps = stackalloc double[DspDesign.MaxDelayTaps];
        int tapCount = DspDesign.DesignDelay(DspDesign.DelayFrames(settings, sampleRate, buffered), taps, out int firstLag);
        Complex response = taps[tapCount - 1];
        for (int index = tapCount - 2; index >= 0; index--)
            response = taps[index] + response * unitDelay;
        response *= Complex.FromPolarCoordinates(1, angle * firstLag) * DspDesign.SignedGain(settings);

        Span<Biquad> sections = stackalloc Biquad[DspDesign.MaxSections];
        int count = DspDesign.DesignFilters(settings, sampleRate, sections);
        for (int index = 0; index < count; index++)
            response *= sections[index].Evaluate(unitDelay);
        return response;
    }
}
