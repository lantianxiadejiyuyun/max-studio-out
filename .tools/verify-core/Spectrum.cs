using System.Numerics;
using AudioDsp.Core;

internal static partial class Program
{
    private static readonly int[] Rates = [44100, Rate, 96000];
    private static readonly int[] ButterworthSlopes = [6, 12, 18, 24, 36, 48];
    private static readonly int[] LinkwitzSlopes = [12, 24, 36, 48];
    private static readonly double[] Probes = [20, 40, 80, 120, 250, 500, 1000, 2000, 5000, 10000, 15000, 20000];
    private static readonly OutputSettings FullChain = Flat with
    {
        HighPass = new(true, 80, 48, FilterType.LinkwitzRiley),
        LowPass = new(true, 16000, 48, FilterType.Butterworth),
        Eq = [new(true, 60, 3, 0.8), new(true, 200, -5, 2), new(true, 400, 4, 4),
              new(true, 1000, 6, 1), new(true, 4000, -10, 3), new(true, 12000, 3, 0.7)],
        DelayMs = 4.01, GainDb = -4, Invert = true
    };

    private static Complex Prototype(FilterSpec spec, bool highPass, double frequency, int rate)
    {
        bool doubled = spec.Type == FilterType.LinkwitzRiley;
        int order = spec.Slope / (doubled ? 12 : 6);
        double ratio = Math.Tan(Math.PI * frequency / rate) / Math.Tan(Math.PI * spec.Frequency / rate);
        Complex point = Complex.ImaginaryOne * ratio;
        if (highPass) point = 1 / point;
        Complex transfer = Complex.One;
        for (int index = 0; index < order; index++)
        {
            var pole = Complex.FromPolarCoordinates(1, Math.PI * (order + 2 * index + 1) / (2 * order));
            transfer *= -pole / (point - pole);
        }
        return doubled ? transfer * transfer : transfer;
    }

    private static void FilterMatrix()
    {
        int sections = 0, samples = 0, audible = 0;
        double maxOracle = 0, maxResponse = 0, maxDb = 0, maxFc = 0;
        foreach (FilterType family in Enum.GetValues<FilterType>())
        foreach (int slope in family == FilterType.Butterworth ? ButterworthSlopes : LinkwitzSlopes)
        {
            double minCutoff = double.PositiveInfinity, maxCutoff = double.NegativeInfinity;
            double sumDeviation = 0;
            foreach (int rate in Rates)
            foreach (double cutoff in new double[] { 20, 80, 1000, 20000 })
            {
                var spec = new FilterSpec(true, cutoff, slope, family);
                var highRoute = Flat with { HighPass = spec };
                var lowRoute = Flat with { LowPass = spec };
                int frames = (int)Math.Ceiling(40 * rate / cutoff) + 512;
                var high = Pulse(highRoute, rate, frames);
                var low = Pulse(lowRoute, rate, frames);
                sections += 2;
                Check(Accepted(Setup with { Outputs = [highRoute] }) && Accepted(Setup with { Outputs = [lowRoute] }),
                    $"validation {spec}");
                Check(high.All(float.IsFinite) && low.All(float.IsFinite), $"finite {spec} {rate}");
                for (int offset = 1; offset < high.Length; offset += 2)
                    if (high[offset] != 0 || low[offset] != 0) { Check(false, $"channel leak {spec}"); break; }
                foreach (double frequency in Probes.Append(cutoff).Append(cutoff * 0.8).Append(Math.Min(cutoff * 1.2, 21000)).Distinct())
                {
                    var highMeasured = Project(high, frequency, rate);
                    var lowMeasured = Project(low, frequency, rate);
                    foreach (bool highPass in new[] { false, true })
                    {
                        var route = highPass ? highRoute : lowRoute;
                        var measured = highPass ? highMeasured : lowMeasured;
                        var analytic = Prototype(spec, highPass, frequency, rate);
                        var predicted = DspResponse.Evaluate(route, rate, frequency);
                        samples++;
                        maxOracle = Math.Max(maxOracle, (measured - analytic).Magnitude);
                        maxResponse = Math.Max(maxResponse, (measured - predicted).Magnitude);
                        if (analytic.Magnitude >= 0.0001)
                        {
                            audible++;
                            maxDb = Math.Max(maxDb, Math.Abs(Db(measured) - Db(analytic)));
                        }
                        if (frequency == cutoff)
                        {
                            double targetDb = family == FilterType.Butterworth ? Db(Math.Sqrt(0.5)) : Db(0.5);
                            minCutoff = Math.Min(minCutoff, Db(measured));
                            maxCutoff = Math.Max(maxCutoff, Db(measured));
                            maxFc = Math.Max(maxFc, Math.Abs(Db(measured) - targetDb));
                        }
                    }
                    if (family == FilterType.LinkwitzRiley)
                        sumDeviation = Math.Max(sumDeviation, Math.Abs(Db(lowMeasured + (slope is 12 or 36 ? -highMeasured : highMeasured))));
                }
            }
            Console.WriteLine($"{family,-14} {slope,2} dB/oct cutoff [{minCutoff:F7}, {maxCutoff:F7}] dB" +
                (family == FilterType.LinkwitzRiley ? $" sum error={sumDeviation:G5} dB HP sign={(slope is 12 or 36 ? "-" : "+")}" : ""));
            Check(sumDeviation < 0.0001, $"LR sum {slope}");
        }
        Console.WriteLine($"Matrix rates=44100,48000,96000 cutoff=20,80,1000,20000 Hz branches={sections} frequencies={samples} |H|>=-80dB points={audible}");
        Console.WriteLine($"Worst complex impulse vs independent poles={maxOracle:G7} vs Evaluate={maxResponse:G7} dB error above -80dB={maxDb:G7} cutoff dB error={maxFc:G7}");
        Check(maxOracle < 2e-6 && maxResponse < 2e-6, "filter complex response");
        Check(maxDb < 0.01 && maxFc < 0.0001, "filter magnitude and cutoff");
    }

    private static void Summation()
    {
        var linked = Routing.SetMode(Setup, RoutingMode.Crossover, 80);
        var high = Pulse(linked.Outputs[0], dual: true);
        var low = Pulse(linked.Outputs[1], dual: true);
        double maxDb = 0, worst = 0;
        for (int index = 0; index <= 600; index++)
        {
            double frequency = 20 * Math.Pow(10, index / 200.0);
            double error = Math.Abs(Db(Project(high, frequency) + Project(low, frequency)));
            if (error > maxDb) worst = frequency;
            maxDb = Math.Max(maxDb, error);
        }
        var highAt = Project(high, 80);
        var lowAt = Project(low, 80);
        Console.WriteLine($"80 Hz LR4 dual-mono impulse HP={Db(highAt):F8} LP={Db(lowAt):F8} sum={Db(highAt + lowAt):F8} dB | 601 log points 20..20k max error={maxDb:G7} dB at {worst:F2} Hz");
        Check(Math.Abs(Db(highAt) + 6.0206) < 0.1 && Math.Abs(Db(lowAt) + 6.0206) < 0.1 && maxDb < 0.1, "plan LR4");
        foreach (double delay in new[] { 4.0, 6.25 })
        {
            var delayed = Pulse(linked.Outputs[0] with { DelayMs = delay }, dual: true);
            var combined = Project(delayed, 80) + lowAt;
            double reference = Math.Abs(Math.Cos(Math.PI * 80 * delay / 1000));
            Console.WriteLine($"80 Hz LR4 with {delay} ms offset sum={Db(combined):F6} dB");
            Check(Math.Abs(combined.Magnitude - reference) < 2e-6, $"LR4 delayed sum {delay}");
        }
    }

    private static Complex EqReference(EqBand band, double frequency, int rate = Rate)
    {
        double ratio = Math.Tan(Math.PI * frequency / rate) / Math.Tan(Math.PI * band.Frequency / rate);
        double amplitude = Math.Pow(10, band.GainDb / 40);
        double real = 1 - ratio * ratio;
        return new Complex(real, ratio * amplitude / band.Q) / new Complex(real, ratio / (amplitude * band.Q));
    }

    private static void Equalization()
    {
        double maxCenter = 0, maxOracle = 0, maxResponse = 0;
        double[] centers = [20, 150, 400, 1000, 3000, 20000];
        double[] widths = [0.1, 1, 2, 20, 0.5, 10];
        for (int slot = 0; slot < centers.Length; slot++)
        foreach (double gain in new double[] { -18, 0, 18 })
        {
            var bands = OutputSettings.DefaultEq();
            var band = new EqBand(true, centers[slot], gain, widths[slot]);
            bands[slot] = band;
            var route = Flat with { Eq = bands };
            var signal = Pulse(route, frames: Rate * 2);
            Check(Accepted(Setup with { Outputs = [route] }), $"valid PEQ slot {slot}");
            maxCenter = Math.Max(maxCenter, Math.Abs(Db(Project(signal, band.Frequency)) - gain));
            foreach (double frequency in Probes.Append(band.Frequency))
            {
                var measured = Project(signal, frequency);
                maxOracle = Math.Max(maxOracle, (measured - EqReference(band, frequency)).Magnitude);
                maxResponse = Math.Max(maxResponse, (measured - DspResponse.Evaluate(route, Rate, frequency)).Magnitude);
            }
            bands[slot] = band with { Enabled = false };
            Check(Pulse(route, frames: 256).SequenceEqual(Pulse(Flat, frames: 256)), $"disabled slot {slot}");
        }
        Console.WriteLine($"PEQ 6 slots x (-18,0,+18 dB), 20..20000 Hz Q=0.1..20 | max center error={maxCenter:G7} dB complex vs reference={maxOracle:G7} vs Evaluate={maxResponse:G7}");
        Check(maxCenter < 0.001 && maxOracle < 1e-5 && maxResponse < 1e-5, "PEQ response");
        var cascade = FullChain with { HighPass = Flat.HighPass, LowPass = Flat.LowPass, DelayMs = 0, GainDb = 0, Invert = false };
        var cascadeSignal = Pulse(cascade);
        double maxCascade = Probes.Max(frequency => (Project(cascadeSignal, frequency) -
            cascade.Eq.Aggregate(Complex.One, (prior, band) => prior * EqReference(band, frequency))).Magnitude);
        Console.WriteLine($"6 simultaneous PEQ, max complex error vs independent product={maxCascade:G7}");
        Check(maxCascade < 1e-5, "six-band cascade");
    }

    private static void GraphicEqualization()
    {
        var centers = GraphicEq.Frequencies.ToArray();
        double ratio = centers[1] / centers[0];
        Check(GraphicEq.Count == 60 && centers.Length == GraphicEq.Count && GraphicEq.LimitDb == 12 &&
            centers[0] == 25 && centers[^1] == 20000 &&
            centers.Zip(centers.Skip(1), (lower, upper) => upper > lower).All(value => value) &&
            centers.Skip(1).Select((frequency, index) => frequency / centers[index]).All(value => Math.Abs(value - ratio) < 1e-12),
            "graphic EQ 60 logarithmic frequency order and limits");
        Span<Biquad> sections = stackalloc Biquad[DspDesign.MaxSections];
        Check(DspDesign.DesignFilters(Flat, Rate, sections) == 0 && DspDesign.DesignFilters(FullChain, Rate, sections) == 14,
            "flat graphic EQ adds no sections");
        double quality = GraphicEq.Quality;
        var bands = centers.Select((center, index) => new EqBand(true, center, index % 2 == 0 ? 6 : -6, quality)).ToArray();
        var chain = FullChain with { GraphicEqDb = bands.Select(band => band.GainDb).ToArray() };
        Check(DspDesign.DesignFilters(chain, Rate, sections) == 74, "both crossovers, six PEQ and sixty graphic bands");
        double maxCenter = 0, maxResponse = 0, maxCascade = 0;
        foreach (int rate in Rates)
        {
            for (int slot = 0; slot < centers.Length; slot++)
            {
                double center = centers[slot];
                var route = Flat with { GraphicEqDb = new double[GraphicEq.Count] };
                route.GraphicEqDb[slot] = slot % 2 == 0 ? 12 : -12;
                var pulse = Pulse(route, rate, Math.Max(8192, (int)(120 * rate / center)));
                var measured = Project(pulse, center, rate);
                maxCenter = Math.Max(maxCenter, Math.Abs(Db(measured) - route.GraphicEqDb[slot]));
                maxResponse = Math.Max(maxResponse, (measured - DspResponse.Evaluate(route, rate, center)).Magnitude);
            }

            var tones = MeasuredTones(chain, rate, Probes, buffered: true);
            for (int index = 0; index < Probes.Length; index++)
            {
                double frequency = Probes[index];
                var expected = DspResponse.Evaluate(FullChain, rate, frequency, buffered: true);
                foreach (var band in bands) expected *= EqReference(band, frequency, rate);
                var predicted = DspResponse.Evaluate(chain, rate, frequency, buffered: true);
                maxCascade = Math.Max(maxCascade, (tones[index] - expected).Magnitude);
                maxResponse = Math.Max(maxResponse, (tones[index] - predicted).Magnitude);
            }
        }
        Console.WriteLine($"Graphic EQ 60 centers x 3 rates: max center error={maxCenter:G7} dB, complex vs Evaluate={maxResponse:G7}, 74-section vs reference={maxCascade:G7}");
        Check(maxCenter < 0.0001 && maxResponse < 2e-6 && maxCascade < 2e-6, "graphic EQ measured gain and phase");

        var treble = Flat with { GraphicEqDb = new double[GraphicEq.Count] };
        treble.GraphicEqDb[^2] = treble.GraphicEqDb[^1] = 12;
        Check(Pulse(treble, 32000, 2048).SequenceEqual(Pulse(Flat, 32000, 2048))
            && DspResponse.Evaluate(treble, 32000, 15968) == Complex.One, "skip bands at and above Nyquist");

        var boost = Flat with
        {
            GainDb = 12, GraphicEqDb = Enumerable.Repeat(12d, GraphicEq.Count).ToArray(),
            Eq = Enumerable.Repeat(new EqBand(true, 1000, 18, 1), 6).ToArray()
        };
        var impulse = Pulse(boost, frames: 3 * Rate);
        var peak = DspResponse.Evaluate(boost, Rate, 1000);
        Check(impulse.All(float.IsFinite) && impulse.TakeLast(2048).All(sample => Math.Abs(sample) < 1e-6)
            && (Project(impulse, 1000) / peak - Complex.One).Magnitude < 1e-5, "maximum stacked boosts stay linear and decay");
        float[] extremes = [float.MaxValue, float.MinValue, 0, 0];
        new DspProcessor(Rate, boost).Process(extremes, 1);
        Check(extremes[0] == float.MaxValue && extremes[1] == float.MinValue && extremes.All(float.IsFinite),
            "stacked boosts cannot overflow float output");
    }
}
