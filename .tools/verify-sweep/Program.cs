using AudioDsp.Audio;
using AudioDsp.Core;

int passed = 0, failed = 0;
AmbientCheck.Run(AssertSweep);
Console.WriteLine($"Offline ambient checks | passed {passed}");
if (args is ["--ambient"]) return 0;
await PhoneSweepCheck.RunAsync(AssertSweep);

foreach (var (lowHz, highHz, peakHz) in new[] { (80, 16000, 1000), (25, 200, 80), (20, 20000, 3150) })
foreach (int rate in new[] { 44100, 48000, 96000 })
{
    var sweep = new SweepCheck(lowHz, highHz, peakHz, rate);
    void Run(string name, Action test)
    {
        string label = $"{lowHz}-{highHz} Hz @ {rate} Hz | {name}";
        try
        {
            test();
            Console.WriteLine($"PASS {label}");
            passed++;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL {label} | {error}");
            failed++;
        }
    }

    Run("output", sweep.CheckOutput);
    Run("flat", sweep.CheckFlat);
    Run($"peak {peakHz} Hz", sweep.CheckPeak);
    Run("one free slot", () => sweep.CheckSlots(1));
    Run("no free slots", () => sweep.CheckSlots(0));
    Run("silence", () => sweep.CheckRejection(Array.Clear));
    Run("noise", () => sweep.CheckRejection(SweepCheck.FillNoise));
    Run("clipping", () => sweep.CheckRejection(SweepCheck.Clip));
    Run("cancellation", sweep.CheckCancellation);
}
void AssertSweep(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    passed++;
    Console.WriteLine($"PASS {description}");
}
void Reject(Action action, string description)
{
    try { action(); }
    catch (Exception error) when (error is ArgumentException or OperationCanceledException or InvalidOperationException)
    {
        AssertSweep(true,description);
        return;
    }
    throw new InvalidOperationException("Unexpected success: " + description);
}
var flat = new OutputSettings();
var common = new SweepSignal(80, 16000, -36);
var leftOnly = common.CreateOutput(48000, 2, flat, SweepChannel.Left);
var rightOnly = common.CreateOutput(48000, 2, flat, SweepChannel.Right);
AssertSweep(leftOnly.Skip(48000).Where((_, index) => (index & 1) == 1).All(sample => Math.Abs(sample) < 1e-8f) &&
    leftOnly.Skip(48000).Where((_, index) => (index & 1) == 0).Any(sample => Math.Abs(sample) > 0.001f),
    "left channel sweep isolates the left output");
AssertSweep(rightOnly.Skip(48000).Where((_, index) => (index & 1) == 0).All(sample => Math.Abs(sample) < 1e-8f) &&
    rightOnly.Skip(48000).Where((_, index) => (index & 1) == 1).Any(sample => Math.Abs(sample) > 0.001f),
    "right channel sweep isolates the right output");
var graphicFrequencies = GraphicEq.Frequencies.ToArray();
var testSweep = new SweepResult([
    new(graphicFrequencies[5], -3, -3), new(graphicFrequencies[10], double.NaN, double.NaN),
    new(graphicFrequencies[16], 4, 2), new(graphicFrequencies[25], 6, 3),
    new(graphicFrequencies[45], -2, -2)
], [], 48) { OutputSampleRate = 44100 };
var measuredRoute = new OutputSettings { DeviceId = "first" };
measuredRoute.GraphicEqDb[16] = 2;
var trace = new SweepTrace(measuredRoute, testSweep);
var suggested = trace.Project(measuredRoute, true, true);
AssertSweep(suggested.Length == GraphicEq.Count && suggested[5].MeasuredDb == -3 && suggested[45].MeasuredDb == -2,
    "60 centers and inclusive sweep edges");
AssertSweep(double.IsNaN(suggested[9].MeasuredDb) && double.IsNaN(suggested[10].MeasuredDb) &&
    double.IsNaN(suggested[11].MeasuredDb) && double.IsNaN(suggested[^1].PredictedDb),
    "unmeasured bands and gaps stay blank");
AssertSweep(Math.Abs(suggested[16].MeasuredDb - 4) < 1e-8 && Math.Abs(suggested[16].PredictedDb - 2) < 1e-8,
    "log-frequency interpolation separates measured and suggested levels");
var tuned = measuredRoute with { GraphicEqDb = new double[GraphicEq.Count], Eq = OutputSettings.DefaultEq(), GainDb = 8, DelayMs = 1 };
tuned.GraphicEqDb[16] = -1;
tuned.Eq[0] = new(true, 1000, -2, 2);
var edited = trace.Project(tuned, false, true);
AssertSweep(edited[16].MeasuredDb == suggested[16].MeasuredDb &&
    edited[16].PredictedDb < suggested[16].PredictedDb - 0.5 &&
    edited[16].PredictedDb > suggested[16].PredictedDb - 2.5,
    "predicted change uses only actual EQ delta, without doubling the original boost or suggestion");
AssertSweep(trace.Project(measuredRoute, false, false).Where(point => double.IsFinite(point.MeasuredDb))
    .All(point => point.PredictedDb == point.MeasuredDb), "returning to the measured EQ restores the original graph");
AssertSweep(trace.Matches(tuned, 44100) && !trace.Matches(tuned, 48000) &&
    !trace.Matches(tuned with { DeviceId = "second" }, 44100) && !trace.Matches(tuned with { Id = "other" }, 44100) &&
    !trace.Matches(tuned with { LowPass = new(true, 100, 24, FilterType.LinkwitzRiley) }, 44100),
    "sweep history is scoped by route, output endpoint, crossover and rate");
Reject(() => new SweepSignal(19,20000,-36), "sub 20 Hz");
Reject(() => new SweepSignal(50,20001,-36), "above 20 kHz");
Reject(() => new SweepSignal(100,199,-36), "too narrow");
Reject(() => new SweepSignal(100,200,-17), "maximum level");
Reject(() => new SweepSignal(100,200,-55), "minimum level");
Reject(() => common.ValidateRate(32000), "Nyquist margin");
Reject(() => common.Analyze([1],48000,48000,flat,default), "short recording");
Reject(() => common.CreateOutput(48000,1,flat with {LowPass=new(true,70,24,FilterType.LinkwitzRiley)}), "outside passband");
Reject(() => DelayCalibration.PreviewSweepAsync(flat,80,16000,-36,new CancellationToken(true)).GetAwaiter().GetResult(), "cancel preview before accessing devices");
Reject(() => DelayCalibration.MeasureSweepAsync("none",flat,80,16000,-36,null,null,new CancellationToken(true)).GetAwaiter().GetResult(), "cancel measurement before accessing devices");
Reject(() => DelayCalibration.MeasureSweepAsync("none",flat with { DeviceId="NONE" },80,16000,-36,null,null,default).GetAwaiter().GetResult(), "identical source and output");
foreach (int cutoff in new[]{80,145})
{
    var sub = flat with {LowPass = new(true,cutoff,24,FilterType.LinkwitzRiley)};
    var signal = new SweepSignal(25,cutoff,-36);
    var measurement = signal.Analyze(signal.CreateOutput(48000,1,sub),48000,48000,sub,default);
    AssertSweep(measurement.Corrections.Length==0 && measurement.Points.Last().MeasuredDb < -3,"crossover retained " + cutoff);
}
var invalid = new float[48000*11/2];
invalid[48000*2] = 0.1f;
Reject(() => common.Analyze(invalid,48000,48000,flat,default),"isolated impulse");
var random = new Random(33);
for (int frame=0;frame<invalid.Length;frame++) invalid[frame]=(random.NextSingle()-0.5f)*0.000044f;
Reject(() => common.Analyze(invalid,48000,48000,flat,default),"-93.1 dBFS noise floor");
for (int frame=48000;frame<48000*5;frame++) invalid[frame]=(float)Math.Sin(Math.Tau*440*frame/48000)*0.05f;
Reject(() => common.Analyze(invalid,48000,48000,flat,default),"steady hum");
for (int frame=48000;frame<48000*5;frame++) invalid[frame]=(random.NextSingle()-0.5f)*0.05f;
Reject(() => common.Analyze(invalid,48000,48000,flat,default),"non-swept noise during measurement");
foreach (var (sourceRate,inputRate) in new[] { (44100,48000),(48000,44100),(96000,48000),(48000,96000) })
{
    var signal = new SweepSignal(100,8000,-36);
    var samples = signal.CreateOutput(sourceRate,1,flat);
    var recording = new float[inputRate*11/2];
    for(int frame=inputRate/10;frame<recording.Length;frame++)
    {
        double source = (frame-inputRate/10.0) * sourceRate / inputRate * 1.0001;
        int index = (int)source;
        recording[frame] = (float)((samples[index]*(1-source+index)+samples[index+1]*(source-index))*0.2+(random.NextDouble()-0.5)*0.00005);
    }
    var response = signal.Analyze(recording,inputRate,sourceRate,flat,default);
    AssertSweep(response.Corrections.Length==0 && response.Points.Count(point=>Math.Abs(point.MeasuredDb)<1.5)>response.Points.Length*0.95, $"mixed rates and drift {sourceRate} -> {inputRate}");
}
Console.WriteLine($"Offline sweep checks | passed {passed}, failed {failed}");
return failed == 0 ? 0 : 1;

internal sealed class SweepCheck(int lowHz, int highHz, int peakHz, int rate)
{
    private const int LevelDb = -36;
    private readonly SweepSignal signal = new(lowHz, highHz, LevelDb);

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static double Db(double amplitude) => 20 * Math.Log10(amplitude);

    private float[] Output(OutputSettings output)
    {
        var original = output.Eq.ToArray();
        var mono = signal.CreateOutput(rate, 1, output);
        Check(output.Eq.SequenceEqual(original), "CreateOutput changed existing EQ");
        Check(mono.Length == rate * 11 / 2, $"Expected 5.5 s, got {mono.Length} frames");
        Check(mono.All(float.IsFinite), "Non-finite output");
        Check(mono.Take(rate / 2).All(sample => sample == 0), "Missing 500 ms leading silence");
        Check(mono.TakeLast(rate * 3 / 5).All(sample => Math.Abs(sample) < 1e-8f), "Missing 600 ms tail");
        double peak = Db(mono.Max(Math.Abs));
        Check(double.IsFinite(peak) && peak <= LevelDb + 0.05, $"Unsafe or silent output {peak:F3} dBFS");
        return mono;
    }

    private float[] Filter(float[] mono, OutputSettings output)
    {
        var stereo = new float[2 * mono.Length];
        for (int frame = 0; frame < mono.Length; frame++)
            stereo[2 * frame] = stereo[2 * frame + 1] = mono[frame];
        new DspProcessor(rate, output).Process(stereo, 1);
        var filtered = new float[mono.Length];
        for (int frame = 0; frame < mono.Length; frame++)
            filtered[frame] = stereo[2 * frame];
        return filtered;
    }

    public void CheckOutput()
    {
        var flat = new OutputSettings();
        var dry = Output(flat);
        double peak = Db(dry.Max(Math.Abs));
        Check(Math.Abs(peak - LevelDb) < 0.05, $"Dry peak {peak:F3} dBFS");
        var stereo = signal.CreateOutput(rate, 2, flat);
        Check(stereo.Length == 2 * dry.Length && Enumerable.Range(0, dry.Length).All(frame =>
            stereo[2 * frame] == dry[frame] && stereo[2 * frame + 1] == dry[frame]), "Stereo mismatch");
        Check(dry.SequenceEqual(Output(flat with { GainDb = 12 })), "Route gain affected dry sweep");

        var filters = new OutputSettings
        {
            HighPass = new(true, lowHz * 1.6, 24, FilterType.LinkwitzRiley),
            LowPass = new(true, highHz / 1.6, 12, FilterType.Butterworth)
        };
        filters.Eq[4] = new(true, peakHz, 5, 2);
        int graphicBand = Enumerable.Range(0, GraphicEq.Count)
            .MinBy(index => Math.Abs(GraphicEq.Frequencies[index] - peakHz));
        filters.GraphicEqDb[graphicBand] = -2;
        var expected = Filter(dry, filters);
        var actual = Output(filters);
        double scale = (double)actual.Max(Math.Abs) / expected.Max(Math.Abs);
        double residual = 0, energy = 0;
        for (int frame = 0; frame < actual.Length; frame++)
        {
            double error = actual[frame] - expected[frame] * scale;
            residual += error * error;
            energy += actual[frame] * actual[frame];
        }
        Check(residual < energy * 1e-6, $"HP/LP/EQ mismatch, relative error {residual / energy:E3}");
        var routed = filters with { GainDb = 12, DelayMs = 75, Invert = true, Channel = ChannelMode.Right };
        Check(actual.SequenceEqual(Output(routed)), "Route gain, delay, polarity or channel affected filtered sweep");
    }

    private float[] Recording(float[] source)
    {
        int delay = rate * 37 / 1000 + 7;
        var recording = new float[source.Length];
        for (int frame = delay; frame < recording.Length; frame++)
            recording[frame] = source[frame - delay] * 0.23f;
        return recording;
    }

    private SweepResult Measure(float[] source, OutputSettings output)
    {
        var original = output.Eq.ToArray();
        var result = signal.Analyze(Recording(source), rate, rate, output, CancellationToken.None);
        Check(output.Eq.SequenceEqual(original), "Analyze changed existing EQ");
        Check(result.SignalToNoiseDb > 10, $"Unexpected clean SNR {result.SignalToNoiseDb:F1} dB");
        Check(result.Points.All(point => double.IsFinite(point.Frequency) && point.Frequency > 0 &&
            !double.IsInfinity(point.MeasuredDb) && !double.IsInfinity(point.PredictedDb)), "Invalid response");
        var valid = result.Points.Where(point => double.IsFinite(point.MeasuredDb) &&
            double.IsFinite(point.PredictedDb) && point.Frequency >= lowHz && point.Frequency <= highHz).ToArray();
        Check(valid.Length >= 6 && valid.Min(point => point.Frequency) <= lowHz * 1.45 &&
            valid.Max(point => point.Frequency) >= highHz / 1.45, $"Insufficient coverage ({valid.Length} points)");
        Check(result.Corrections.Length <= original.Count(band => !band.Enabled), "Exceeded free EQ slots");
        foreach (var band in result.Corrections)
            Check(band.Enabled && band.GainDb is >= -6 and < 0 && band.Q is >= 0.1 and <= 20 &&
                band.Frequency >= lowHz && band.Frequency <= highHz && !original.Contains(band),
                $"Invalid or repeated EQ {band}");
        if (result.Corrections.Length == 0)
            Check(valid.All(point => Math.Abs(point.MeasuredDb - point.PredictedDb) < 0.05),
                "Prediction changed without a correction");
        return result with { Points = valid };
    }

    public void CheckFlat()
    {
        var output = new OutputSettings();
        var result = Measure(Output(output), output);
        double deviation = result.Points.Where(point => point.Frequency >= lowHz * 1.1 && point.Frequency <= highHz / 1.1)
            .Max(point => Math.Abs(point.MeasuredDb));
        Check(deviation < 1.5, $"Delayed, attenuated sweep deviates by {deviation:F2} dB");
        Check(result.Corrections.Length == 0, "Spurious EQ on a flat response");
    }

    public void CheckPeak()
    {
        var output = new OutputSettings();
        var room = new OutputSettings();
        room.Eq[0] = new(true, peakHz, 8, 2);
        var result = Measure(Filter(Output(output), room), output);
        var strongest = result.Points.MaxBy(point => point.MeasuredDb)!;
        Check(Math.Abs(Math.Log2(strongest.Frequency / peakHz)) < 0.25, $"Peak at {strongest.Frequency:F1} Hz");
        Check(result.Corrections.Length > 0, "Missing peak correction");

        var correction = new OutputSettings();
        result.Corrections.CopyTo(correction.Eq, 0);
        var near = result.Points.Where(point => Math.Abs(Math.Log2(point.Frequency / peakHz)) <= 0.4).ToArray();
        var far = result.Points.Where(point => Math.Abs(Math.Log2(point.Frequency / peakHz)) >= 0.85).ToArray();
        double Height(Func<ResponsePoint, double> level) => near.Max(level) - far.Average(level);
        double Response(OutputSettings settings, ResponsePoint point) =>
            Db(DspResponse.Evaluate(settings, rate, point.Frequency).Magnitude);
        double measured = Height(point => point.MeasuredDb);
        double predicted = Height(point => point.PredictedDb);
        double before = Height(point => Response(room, point));
        double after = Height(point => Response(room, point) + Response(correction, point));
        Console.WriteLine($"  {rate} Hz | peak {peakHz} Hz | SNR {result.SignalToNoiseDb:F1} dB | " +
            $"measured/predicted {measured:F2}/{predicted:F2} dB | DSP {before:F2}/{after:F2} dB | EQ {result.Corrections.Length}");
        Check(measured > 4 && Math.Abs(measured - before) < 2.5, "Unexpected +8 dB Q=2 peak height");
        Check(predicted < measured - 1 && after < before - 1, "Peak did not improve by at least 1 dB");
        Check(Math.Abs((measured - predicted) - (before - after)) < 2, "Prediction disagrees with DSP correction");
    }

    public void CheckSlots(int free)
    {
        var output = new OutputSettings();
        for (int index = 0; index < output.Eq.Length; index++)
            output.Eq[index] = output.Eq[index] with { Enabled = free == 0 || index != 2, GainDb = -0.75, Q = 3 };
        var room = new OutputSettings();
        room.Eq[0] = new(true, peakHz, 8, 2);
        room.Eq[1] = new(true, peakHz / 2.5, 8, 2);
        var result = Measure(Filter(Output(output), room), output);
        Check(result.Points.Max(point => point.MeasuredDb) - result.Points.Min(point => point.MeasuredDb) > 4,
            "Occupied EQ slots hid the test peaks");
        Check(result.Corrections.Length == free, $"Expected {free} new cuts, got {result.Corrections.Length}");
    }

    public static void FillNoise(float[] samples)
    {
        var random = new Random(45678);
        for (int frame = 0; frame < samples.Length; frame++)
            samples[frame] = (random.NextSingle() - 0.5f) * 0.02f;
    }

    public static void Clip(float[] samples)
    {
        for (int frame = 0; frame < samples.Length; frame++)
            samples[frame] = Math.Clamp(samples[frame] * 100, -1f, 1f);
        Check(samples.Any(sample => Math.Abs(sample) == 1), "Clipping fixture did not reach full scale");
    }

    public void CheckRejection(Action<float[]> corrupt)
    {
        var output = new OutputSettings();
        var recording = Output(output).ToArray();
        corrupt(recording);
        try { signal.Analyze(recording, rate, rate, output, CancellationToken.None); }
        catch (InvalidOperationException) { return; }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid recording accepted");
    }

    public void CheckCancellation()
    {
        var output = new OutputSettings();
        var recording = Recording(Output(output));
        try { signal.Analyze(recording, rate, rate, output, new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Cancellation ignored");
    }
}
