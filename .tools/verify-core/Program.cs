using System.Globalization;
using System.Numerics;
using AudioDsp.Core;

internal static partial class Program
{
    private const int Rate = 48000;
    private static readonly OutputSettings Flat = new() { Id = "route-A", DeviceId = "render-A" };
    private static readonly OutputSettings Sub = new() { Id = "route-B", DeviceId = "render-B" };
    private static readonly EngineSettings Setup = new() { InputId = "source-A", Outputs = [Flat, Sub] };
    private static int checks;
    private static int failures;
    private static int findings;

    private static int Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"VerifyCore | {DateTime.UtcNow:O} | .NET {Environment.Version} | offline | synthetic stereo");
        Run("edge probes", EdgeProbes);
        Run("buffered relative phase and gain", BufferedTones);
        Run("buffered fractional grid", FractionalGrid);
        Run("buffered ring wrap", BufferedWrap);
        Run("crossover matrix", FilterMatrix);
        Run("LR4 summation", Summation);
        Run("parametric EQ", Equalization);
        Run("graphic EQ", GraphicEqualization);
        Run("channel, polarity and gain", Channels);
        Run("delay and sine response", Delays);
        Run("routing", Routes);
        Run("Windows source volume", WindowsVolume);
        Run("loudness", Loudness);
        Run("track changes", TrackChanges);
        Run("preset acceptance", Presets);
        Run("live transitions", Transitions);
        Run("steady state allocation, direct", () => Allocations(false));
        Run("steady state allocation, buffered", () => Allocations(true));
        Console.WriteLine($"RESULT checks={checks} failed={failures} findings={findings}");
        return failures == 0 ? 0 : 1;
    }

    private static void Loudness()
    {
        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            var processor = new LoudnessProcessor(rate);
            float[] stereo = new float[rate * 2];
            for (int index = 0; index < stereo.Length; index += 2)
            {
                stereo[index] = 0.02f;
                stereo[index + 1] = -0.01f;
            }
            var original = stereo.ToArray();
            processor.Process(stereo, false);
            Check(stereo.SequenceEqual(original), "loudness bypass");
            processor.Process(stereo, true);
            Check(Math.Abs(Db(stereo[^2] / 0.02f) - 9) < 0.02 && stereo[^2] == -2 * stereo[^1], "boost and stereo balance");
            float[] transient = [1, -0.5f, 0.95f, 0.4f];
            processor.Process(transient, true);
            Check(transient[0] == 1 && transient[1] == -0.5f && transient.All(sample => Math.Abs(sample) <= 1), "transient protection");
            processor.Process(stereo, true);
            processor.Process(original, false);
            Check(original[^2] == 0.02f && original[^1] == -0.01f, "restore unity");
            Array.Clear(stereo);
            processor.Process(stereo, true);
            Check(stereo.All(sample => sample == 0), "silence remains silent");
        }
    }

    private static void Run(string title, Action test)
    {
        int initial = checks;
        int priorFailures = failures;
        try { test(); }
        catch (Exception error) { Check(false, error.ToString()); }
        Console.WriteLine($"GROUP {title} checks={checks - initial} failed={failures - priorFailures}");
    }

    private static void Check(bool success, string label)
    {
        checks++;
        if (success) return;
        failures++;
        if (failures <= 40) Console.WriteLine($"FAIL {label}");
    }

    private static void Finding(bool observed, string label)
    {
        if (!observed) return;
        findings++;
        Console.WriteLine($"OBSERVATION {label}");
    }

    private static double Db(double magnitude) => 20 * Math.Log10(magnitude);
    private static double Db(Complex value) => Db(value.Magnitude);

    private static float[] Pulse(OutputSettings route, int rate = Rate, int frames = Rate, bool dual = false, bool buffered = false)
    {
        var signal = new float[frames * 2];
        signal[0] = 1;
        if (dual) signal[1] = 1;
        new DspProcessor(rate, route, buffered).Process(signal, 1);
        return signal;
    }

    private static Complex Project(float[] signal, double frequency, int rate = Rate, int first = 0, int channel = 0)
    {
        double omega = -Math.Tau * frequency / rate;
        double real = 0, imaginary = 0;
        for (int frame = first; frame < signal.Length / 2; frame++)
        {
            double sample = signal[2 * frame + channel];
            if (sample == 0) continue;
            var (sine, cosine) = Math.SinCos(omega * frame);
            real += sample * cosine;
            imaginary += sample * sine;
        }
        return new Complex(real, imaginary);
    }

    private static bool Accepted(EngineSettings setup, bool starting = true)
    {
        try { Routing.Validate(setup, starting); return true; }
        catch (InvalidDataException) { return false; }
    }

    private static void EdgeProbes()
    {
        var shortDelay = Flat with { DelayMs = 0.01 };
        var pulse = Pulse(shortDelay, frames: 256);
        Console.WriteLine($"DIRECT reference only, 0.01 ms pulse at 48 kHz: y[0]={pulse[0]:F8}, y[1]={pulse[2]:F8}");
        foreach (int frequency in new[] { 80, 1000, 10000, 20000 })
        {
            var measured = Project(pulse, frequency);
            var predicted = DspResponse.Evaluate(shortDelay, Rate, frequency);
            Console.WriteLine($"  {frequency,5} Hz | measured={Db(measured):F6} dB | predicted={Db(predicted):F6} dB | phase={measured.Phase * 180 / Math.PI:F5} deg");
            Check((measured - predicted).Magnitude < 1e-6, $"short delay response at {frequency}");
        }
        var direct = new float[1024];
        direct[0] = 1;
        new DspProcessor(Rate, Flat with { DelayMs = 4 }).Process(direct, 1);
        var baseline = Pulse(Flat, frames: 512, buffered: true);
        var shifted = Pulse(Flat with { DelayMs = 4 }, frames: 512, buffered: true);
        int directLag = Array.IndexOf(direct, 1f) / 2;
        int baseLag = Array.IndexOf(baseline, 1f) / 2;
        int totalLag = Array.IndexOf(shifted, 1f) / 2;
        Console.WriteLine($"48k 4 ms pulse: default={directLag}, buffered zero={baseLag}, buffered total={totalLag}, relative={totalLag - baseLag} frames");
        Check(directLag == 192 && baseLag == 48 && totalLag == 240, "1 ms shared buffer and direct 4 ms");
        var loop = Setup with { Loopback = true, InputId = "render-a" };
        var output = new DeviceInfo(Flat.DeviceId, "output", false, Rate, 2, false);
        bool allow = Routing.CanOutput(loop, output);
        bool start = Accepted(loop);
        Check(!allow && !start, "case-insensitive loopback exclusion at selection and startup");
        var linked = Setup with { Mode = RoutingMode.Crossover };
        bool linkedFile = Accepted(linked, false), linkedStart = Accepted(linked);
        Check(!linkedFile && !linkedStart, "Crossover with both filters off");
        Console.WriteLine($"Case-only feedback IDs allowed: CanOutput={allow} start={start}. Unfiltered Crossover accepted: file={linkedFile} start={linkedStart}");
        var filteredMonitor = Flat with { Id = "route-C", DeviceId = "render-C", HighPass = Flat.HighPass with { Enabled = true } };
        var three = Routing.SetMode(Setup with { Outputs = [Flat, Sub, filteredMonitor] }, RoutingMode.Crossover);
        Finding(three.Outputs[2].HighPass.Enabled, "switching to Crossover retains a pre-existing HP on route 3. Full-range monitoring depends on prior settings.");
    }
}
