using System.Numerics;

namespace AudioDsp.Core;

public enum ChannelMode { Stereo, Left, Right, Mono }
public enum FilterType { LinkwitzRiley, Butterworth }
public enum RoutingMode { Custom, Mirror, Crossover }
public enum VolumeMode { Manual, Follow, MuteOnly }

public sealed record FilterSpec(bool Enabled, double Frequency, int Slope, FilterType Type);
public sealed record EqBand(bool Enabled, double Frequency, double GainDb, double Q);
public sealed record NoiseProfile(string InputId, bool Loopback, int SampleRate, double LevelDb, double[] Powers)
{
    public static int WindowSize(int rate) => rate == 96000 ? 2048 : 1024;
}
public sealed record NoiseSettings(NoiseProfile Profile, bool Enabled = true, int ReductionDb = 12);

public static class GraphicEq
{
    public const int LegacyCount = 30;
    public const int Count = 60;
    public const double LimitDb = 12;
    private static readonly double[] LegacyFrequencies =
        [25, 31.5, 40, 50, 63, 80, 100, 125, 160, 200, 250, 315, 400, 500, 630,
         800, 1000, 1250, 1600, 2000, 2500, 3150, 4000, 5000, 6300, 8000, 10000, 12500, 16000, 20000];
    private static readonly double[] CurrentFrequencies = CreateFrequencies();

    public static ReadOnlySpan<double> Frequencies => CurrentFrequencies;
    public static double Quality => 1 / (Math.Sqrt(CurrentFrequencies[1] / CurrentFrequencies[0]) -
        1 / Math.Sqrt(CurrentFrequencies[1] / CurrentFrequencies[0]));

    public static double[] Normalize(double[]? gains)
    {
        if (gains is null) return null!;
        return gains.Length == LegacyCount ? ExpandLegacy(gains) : gains;
    }

    public static double[] ExpandLegacy(ReadOnlySpan<double> gains)
    {
        if (gains.Length != LegacyCount)
            throw new ArgumentException($"Legacy graphic EQ requires {LegacyCount} gains.", nameof(gains));

        var expanded = new double[Count];
        for (int index = 0; index < expanded.Length; index++)
        {
            double frequency = CurrentFrequencies[index];
            if (frequency <= LegacyFrequencies[0])
            {
                expanded[index] = gains[0];
                continue;
            }
            if (frequency >= LegacyFrequencies[^1])
            {
                expanded[index] = gains[^1];
                continue;
            }

            int upper = Array.BinarySearch(LegacyFrequencies, frequency);
            if (upper < 0) upper = ~upper;
            int lower = upper - 1;
            double position = Math.Log(frequency / LegacyFrequencies[lower]) /
                Math.Log(LegacyFrequencies[upper] / LegacyFrequencies[lower]);
            expanded[index] = gains[lower] + (gains[upper] - gains[lower]) * position;
        }
        return expanded;
    }

    private static double[] CreateFrequencies()
    {
        var frequencies = new double[Count];
        double ratio = Math.Log(20000d / 25d) / (Count - 1);
        for (int index = 0; index < frequencies.Length; index++)
            frequencies[index] = 25d * Math.Exp(ratio * index);
        frequencies[0] = 25;
        frequencies[^1] = 20000;
        return frequencies;
    }
}

public sealed record OutputSettings
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public bool Muted { get; init; }
    public bool Solo { get; init; }
    public double GainDb { get; init; }
    public double DelayMs { get; init; }
    public bool Invert { get; init; }
    public ChannelMode Channel { get; init; }
    public FilterSpec HighPass { get; init; } = new(false, 80, 24, FilterType.LinkwitzRiley);
    public FilterSpec LowPass { get; init; } = new(false, 80, 24, FilterType.LinkwitzRiley);
    public EqBand[] Eq { get; init; } = DefaultEq();
    private double[]? graphicEqDb = new double[GraphicEq.Count];
    public double[] GraphicEqDb
    {
        get => graphicEqDb!;
        init => graphicEqDb = GraphicEq.Normalize(value);
    }

    public static EqBand[] DefaultEq() => new[] { 60, 150, 400, 1000, 3000, 10000 }
        .Select(frequency => new EqBand(false, frequency, 0, 1)).ToArray();
}

public sealed record EngineSettings
{
    public static int StreamRate(int nativeRate) => nativeRate is 44100 or 48000 or 96000 ? nativeRate : 48000;

    public string InputId { get; init; } = "";
    public string InputName { get; init; } = "";
    public bool Loopback { get; init; }
    public double MasterDb { get; init; } = -20;
    public string VolumeSourceId { get; init; } = "";
    public VolumeMode VolumeMode { get; init; }
    public bool Loudness { get; init; }
    public NoiseSettings? Noise { get; init; }
    public bool Muted { get; init; }
    public int BufferMs { get; init; } = 50;
    public RoutingMode Mode { get; init; } = RoutingMode.Custom;
    public double CrossoverHz { get; init; } = 80;
    public OutputSettings[] Outputs { get; init; } = [];
}

public sealed record DeviceInfo(string Id, string Name, bool IsInput, int SampleRate, int Channels, bool IsDefault,
    bool IsUsb = false, string? ControllerId = null);
public sealed record SourceVolume(string DeviceId, int Percent, bool Muted, double RelativeDb);
public readonly record struct MasterLevel(double Db, bool Muted)
{
    public float Gain => Muted ? 0 : (float)Math.Pow(10, Db / 20);
}
public sealed record EngineStatus(bool Running, string Message, double InputPeak, int SampleRate, RouteStatus[] Routes,
    long Discontinuities = 0, long SmoothedCuts = 0)
{
    public double[] SpectrumDb { get; init; } =
        Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray();
    public double[] LeftSpectrumDb { get; init; } =
        Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray();
    public double[] RightSpectrumDb { get; init; } =
        Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray();
    public double LeftPeak { get; init; }
    public double RightPeak { get; init; }
}
public sealed record RouteStatus(string Id, bool Active, string Message, double Peak, double BufferedMs, double DriftPpm, long Underruns, long Overruns, bool Clipped, double AlignmentErrorMs = double.NaN);

public static class RealtimeSpectrumInfo
{
    public const int BinCount = 64;
    public const double MinimumFrequencyHz = 20;
    public const double MaximumFrequencyHz = 20000;
    public const double FloorDb = -120;
}

public sealed class RealtimeSpectrumAnalyzer : IDisposable
{
    private const int FftSize = 1024;
    private const int HopSize = FftSize / 2;
    private const int RingFrames = 8192;
    private const int RingMask = RingFrames - 1;

    private readonly float[] _ring = new float[RingFrames * 2];
    private readonly Complex[] _leftFft = new Complex[FftSize];
    private readonly Complex[] _rightFft = new Complex[FftSize];
    private readonly Complex[] _twiddles = new Complex[FftSize / 2];
    private readonly float[] _window = new float[FftSize];
    private readonly double[][][] _published =
    [
        [
            Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray(),
            Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray()
        ],
        [
            Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray(),
            Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray()
        ]
    ];
    private readonly int[] _firstBins = new int[RealtimeSpectrumInfo.BinCount];
    private readonly int[] _lastBins = new int[RealtimeSpectrumInfo.BinCount];
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly double _windowSum;
    private volatile bool _stopping;
    private long _writeFrame;
    private long _readFrame;
    private int _sampleRate = 48000;
    private int _bandsRate;
    private int _publishedIndex;
    private int _submitGate;
    private int _disposed;
    private float _leftPeak;
    private float _rightPeak;

    public RealtimeSpectrumAnalyzer()
    {
        double windowSum = 0;
        for (int index = 0; index < FftSize; index++)
        {
            _window[index] = 0.5f - 0.5f * MathF.Cos(MathF.Tau * index / (FftSize - 1));
            windowSum += _window[index];
        }
        _windowSum = windowSum;
        for (int index = 0; index < _twiddles.Length; index++)
            _twiddles[index] = Complex.FromPolarCoordinates(1, -Math.Tau * index / FftSize);

        _thread = new Thread(Analyze)
        {
            IsBackground = true,
            Name = "AudioDSP Spectrum"
        };
        _thread.Start();
    }

    public void Submit(ReadOnlySpan<float> stereo, int sampleRate)
    {
        if (_stopping || sampleRate <= 0 || Interlocked.CompareExchange(ref _submitGate, 1, 0) != 0)
            return;
        try
        {
            Volatile.Write(ref _sampleRate, sampleRate);
            long write = Volatile.Read(ref _writeFrame);
            long read = Volatile.Read(ref _readFrame);
            bool submitted = false;
            float blockLeftPeak = 0;
            float blockRightPeak = 0;
            for (int offset = 0; offset + 1 < stereo.Length; offset += 2)
            {
                float left = stereo[offset];
                float right = stereo[offset + 1];
                if (!float.IsFinite(left)) left = 0;
                if (!float.IsFinite(right)) right = 0;
                blockLeftPeak = Math.Max(blockLeftPeak, Math.Abs(left));
                blockRightPeak = Math.Max(blockRightPeak, Math.Abs(right));
                if (write - read >= RingFrames)
                {
                    read = Volatile.Read(ref _readFrame);
                    if (write - read >= RingFrames)
                        continue;
                }

                int index = (int)(write & RingMask) * 2;
                _ring[index] = left;
                _ring[index + 1] = right;
                write++;
                submitted = true;
            }

            PublishPeak(ref _leftPeak, blockLeftPeak);
            PublishPeak(ref _rightPeak, blockRightPeak);
            if (!submitted)
                return;
            Volatile.Write(ref _writeFrame, write);
            _wake.Set();
        }
        finally
        {
            Volatile.Write(ref _submitGate, 0);
        }
    }

    public double[] SnapshotDb()
    {
        var result = new double[RealtimeSpectrumInfo.BinCount];
        int index = Volatile.Read(ref _publishedIndex);
        for (int band = 0; band < result.Length; band++)
            result[band] = Math.Max(_published[index][0][band], _published[index][1][band]);
        return result;
    }

    public (double[] Left, double[] Right) SnapshotChannels()
    {
        var left = new double[RealtimeSpectrumInfo.BinCount];
        var right = new double[RealtimeSpectrumInfo.BinCount];
        int index = Volatile.Read(ref _publishedIndex);
        Array.Copy(_published[index][0], left, left.Length);
        Array.Copy(_published[index][1], right, right.Length);
        return (left, right);
    }

    public (double Left, double Right) TakePeaks() =>
        (Interlocked.Exchange(ref _leftPeak, 0), Interlocked.Exchange(ref _rightPeak, 0));

    private void Analyze()
    {
        long read = 0;
        while (!_stopping)
        {
            bool processed = false;
            for (int count = 0; count < 3 && TryAnalyze(ref read); count++)
                processed = true;
            if (!processed)
                _wake.WaitOne(25);
        }
        Volatile.Write(ref _readFrame, read);
    }

    private bool TryAnalyze(ref long read)
    {
        long write = Volatile.Read(ref _writeFrame);
        if (write - read < FftSize)
            return false;

        int rate = Volatile.Read(ref _sampleRate);
        if (rate != _bandsRate)
            BuildBands(rate);

        for (int frame = 0; frame < FftSize; frame++)
        {
            int index = (int)((read + frame) & RingMask) * 2;
            _leftFft[frame] = new Complex(_ring[index] * _window[frame], 0);
            _rightFft[frame] = new Complex(_ring[index + 1] * _window[frame], 0);
        }
        Transform(_leftFft);
        Transform(_rightFft);

        int previous = Volatile.Read(ref _publishedIndex);
        int target = previous == 0 ? 1 : 0;
        PublishSpectrum(_published[target][0], _leftFft);
        PublishSpectrum(_published[target][1], _rightFft);
        Volatile.Write(ref _publishedIndex, target);
        read += HopSize;
        Volatile.Write(ref _readFrame, read);
        return true;
    }

    private void BuildBands(int rate)
    {
        double nyquist = rate * 0.5;
        double maximum = Math.Min(RealtimeSpectrumInfo.MaximumFrequencyHz, nyquist);
        double ratio = maximum / RealtimeSpectrumInfo.MinimumFrequencyHz;
        for (int band = 0; band < RealtimeSpectrumInfo.BinCount; band++)
        {
            double low = RealtimeSpectrumInfo.MinimumFrequencyHz *
                Math.Pow(ratio, (double)band / RealtimeSpectrumInfo.BinCount);
            double high = RealtimeSpectrumInfo.MinimumFrequencyHz *
                Math.Pow(ratio, (double)(band + 1) / RealtimeSpectrumInfo.BinCount);
            _firstBins[band] = Math.Max(1, (int)Math.Floor(low * FftSize / rate));
            _lastBins[band] = Math.Min(FftSize / 2, (int)Math.Ceiling(high * FftSize / rate));
            if (_lastBins[band] < _firstBins[band])
                _lastBins[band] = _firstBins[band];
        }
        _bandsRate = rate;
    }

    private void PublishSpectrum(double[] spectrum, Complex[] fft)
    {
        double scale = 2 / _windowSum;
        for (int band = 0; band < spectrum.Length; band++)
        {
            int first = _firstBins[band];
            int last = _lastBins[band];
            double power = 0;
            for (int bin = first; bin <= last; bin++)
                power += fft[bin].Real * fft[bin].Real + fft[bin].Imaginary * fft[bin].Imaginary;
            double amplitude = Math.Sqrt(power) * scale;
            spectrum[band] = amplitude > 1e-6
                ? Math.Max(RealtimeSpectrumInfo.FloorDb, 20 * Math.Log10(amplitude))
                : RealtimeSpectrumInfo.FloorDb;
        }
    }

    private void Transform(Complex[] fft)
    {
        int reversed = 0;
        for (int index = 1; index < fft.Length; index++)
        {
            int bit = fft.Length / 2;
            while ((reversed & bit) != 0)
            {
                reversed ^= bit;
                bit >>= 1;
            }
            reversed |= bit;
            if (index < reversed)
                (fft[index], fft[reversed]) = (fft[reversed], fft[index]);
        }

        for (int width = 2; width <= fft.Length; width *= 2)
        {
            int half = width / 2;
            int step = fft.Length / width;
            for (int start = 0; start < fft.Length; start += width)
            for (int index = 0; index < half; index++)
            {
                var even = fft[start + index];
                var odd = fft[start + index + half] * _twiddles[index * step];
                fft[start + index] = even + odd;
                fft[start + index + half] = even - odd;
            }
        }
    }

    private static void PublishPeak(ref float target, float value)
    {
        float previous = Volatile.Read(ref target);
        while (value > previous)
        {
            float observed = Interlocked.CompareExchange(ref target, value, previous);
            if (observed == previous)
                return;
            previous = observed;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stopping = true;
        _wake.Set();
        _thread.Join();
        while (Volatile.Read(ref _submitGate) != 0)
            Thread.Yield();
        _wake.Dispose();
    }
}
