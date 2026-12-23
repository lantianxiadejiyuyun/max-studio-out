using AudioDsp.Core;

namespace AudioDsp.Audio;

public sealed class SweepTrace
{
    private readonly OutputSettings original;
    private readonly OutputSettings measuredEq;
    private readonly int sampleRate;
    private readonly ResponsePoint[] points;
    private readonly ResponsePoint[] bands;

    public SweepTrace(OutputSettings output, SweepResult sweep)
    {
        original = output;
        measuredEq = new OutputSettings { Eq = [.. output.Eq], GraphicEqDb = [.. output.GraphicEqDb] };
        sampleRate = sweep.OutputSampleRate;
        points = [.. sweep.Points];
        bands = GraphicEq.Frequencies.ToArray().Select(Interpolate).ToArray();
    }

    public bool Matches(OutputSettings route, int rate) =>
        original.Id == route.Id && original.DeviceId == route.DeviceId && original.Channel == route.Channel &&
        original.HighPass == route.HighPass && original.LowPass == route.LowPass && rate == sampleRate;

    private ResponsePoint Interpolate(double hz)
    {
        var missing = new ResponsePoint(hz, double.NaN, double.NaN);
        int upper = Array.FindIndex(points, point => point.Frequency >= hz - 1e-7);
        if (upper < 0) return missing;
        var end = points[upper];
        if (Math.Abs(end.Frequency - hz) < 1e-7) return end with { Frequency = hz };
        if (upper == 0) return missing;
        var start = points[upper - 1];
        if (!double.IsFinite(start.MeasuredDb) || !double.IsFinite(end.MeasuredDb)) return missing;
        double fraction = Math.Log(hz / start.Frequency) / Math.Log(end.Frequency / start.Frequency);
        double Blend(double left, double right) => left + (right - left) * fraction;
        return new ResponsePoint(hz, Blend(start.MeasuredDb, end.MeasuredDb), Blend(start.PredictedDb, end.PredictedDb));
    }

    public ResponsePoint[] Project(OutputSettings route, bool showSuggestions, bool bandCenters)
    {
        var source = bandCenters ? bands : points;
        if (showSuggestions) return [.. source];
        var currentEq = measuredEq with { Eq = route.Eq, GraphicEqDb = route.GraphicEqDb };
        var projected = new ResponsePoint[source.Length];
        for (int index = 0; index < source.Length; index++)
        {
            var point = source[index];
            double delta = 0;
            if (double.IsFinite(point.MeasuredDb))
            {
                double before = DspResponse.Evaluate(measuredEq, sampleRate, point.Frequency).Magnitude;
                double after = DspResponse.Evaluate(currentEq, sampleRate, point.Frequency).Magnitude;
                delta = 20 * Math.Log10(after / before);
            }
            projected[index] = point with { PredictedDb = point.MeasuredDb + delta };
        }
        return projected;
    }
}
