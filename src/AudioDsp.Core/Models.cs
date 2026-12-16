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
    long Discontinuities = 0, long SmoothedCuts = 0);
public sealed record RouteStatus(string Id, bool Active, string Message, double Peak, double BufferedMs, double DriftPpm, long Underruns, long Overruns, bool Clipped, double AlignmentErrorMs = double.NaN);
