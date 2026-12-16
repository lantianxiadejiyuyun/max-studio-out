using AudioDsp.Core;
using NAudio.CoreAudioApi;

namespace AudioDsp.Audio;

public interface IRemoteMicrophone
{
    int SampleRate { get; }
    Task<float[]> RecordAsync(string title, int durationMs, Action<CancellationToken> play, CancellationToken token);
}

public sealed record CalibrationStep(int Index, int Count, string Title, double? AmbientDb = null);

public static partial class DelayCalibration
{
    public static async Task<CalibrationPlan> CalibrateAllAsync(OutputSettings[] outputs, string? microphoneId,
        IRemoteMicrophone? phone, int levelDb, IProgress<CalibrationStep>? progress, IProgress<float>? peaks,
        CancellationToken token, bool filterAmbient = true)
    {
        token.ThrowIfCancellationRequested();
        if (outputs.Length == 0 || outputs.Any(route => string.IsNullOrWhiteSpace(route.DeviceId)) ||
            outputs.DistinctBy(route => route.DeviceId, AudioDevices.IdComparer).Count() != outputs.Length)
            throw new ArgumentException("请至少选择一台在线的独立播放设备。");
        if ((phone == null) == string.IsNullOrWhiteSpace(microphoneId))
            throw new ArgumentException("请选择电脑麦克风，或先连接手机麦克风。");
        if (levelDb is < -54 or > -18) throw new ArgumentOutOfRangeException(nameof(levelDb));
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("已有试听或校准在进行中。");
        try
        {
            return await Task.Run(async () =>
            {
                int micRate = phone?.SampleRate ?? Inspect(microphoneId!, DataFlow.Capture, "麦克风");
                var levels = new EndpointLevel[outputs.Length];
                var ranges = new (int Low, int High)[outputs.Length];
                for (int index = 0; index < outputs.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var route = outputs[index];
                    int rate = Inspect(route.DeviceId, DataFlow.Render, route.Name);
                    levels[index] = CalibrationPlan.ReadEndpoint(route.DeviceId);
                    ranges[index] = SweepRange(route, Math.Min(micRate, rate));
                }

                var measurements = new RouteMeasurement[outputs.Length];
                AmbientNoise? ambient = null;
                int step = 0;
                int total = 2 * outputs.Length - (filterAmbient ? 0 : 1);
                string Report(string title)
                {
                    token.ThrowIfCancellationRequested();
                    var current = new CalibrationStep(++step, total, title, ambient?.LevelDb);
                    progress?.Report(current);
                    return $"{current.Index} / {current.Count}   {title}";
                }

                if (filterAmbient)
                {
                    string title = Report("采集环境底噪  ·  3 秒");
                    ambient = phone == null ? MeasureAmbient(microphoneId!, peaks, token)
                        : await RemoteAmbient(phone, title, token, peaks).ConfigureAwait(false);
                }

                for (int index = 0; index < outputs.Length; index++)
                {
                    var route = outputs[index];
                    var (low, high) = ranges[index];
                    string title = Report($"{route.Name}  ·  音量与 EQ  ·  {low}～{high} Hz");
                    var signal = new SweepSignal(low, high, levelDb);
                    var result = phone == null
                        ? MeasureSweep(microphoneId!, route, signal, null, peaks, token, ambient)
                        : await RemoteSweep(phone, title, route, signal, token, ambient, peaks).ConfigureAwait(false);
                    measurements[index] = new RouteMeasurement(route, result, 0, levels[index]);
                }

                int anchor = Array.FindIndex(outputs, route => !IsBass(route));
                var reference = outputs[Math.Max(0, anchor)];
                for (int index = 0; index < outputs.Length; index++)
                {
                    var route = outputs[index];
                    if (route.Id == reference.Id) continue;
                    bool bass = IsBass(route) || IsBass(reference);
                    string title = Report($"{reference.Name} ＋ {route.Name}  ·  {(bass ? "低频" : "宽频")}延迟");
                    var result = phone == null
                        ? Measure(microphoneId!, reference.DeviceId, route.DeviceId, null, token, bass, levelDb, peaks)
                        : await RemoteDelay(phone, title, (reference.DeviceId, reference.Name),
                            (route.DeviceId, route.Name), bass, levelDb, token, peaks).ConfigureAwait(false);
                    measurements[index] = measurements[index] with { ArrivalMs = result.DifferenceMs };
                }
                token.ThrowIfCancellationRequested();
                return CalibrationPlan.Create(measurements);
            }, token).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref active, 0); }
    }

    private static bool IsBass(OutputSettings output) => output.LowPass is { Enabled: true, Frequency: <= 400 };

    internal static (int Low, int High) SweepRange(OutputSettings route, int rate)
    {
        int high = Math.Min(SweepLimitHz(rate), route.LowPass.Enabled ? (int)Math.Floor(route.LowPass.Frequency) : 16000);
        int low = route.HighPass.Enabled ? (int)Math.Ceiling(route.HighPass.Frequency) : IsBass(route) ? 25 : 80;
        low = Math.Max(20, low);
        if (high < low * 2)
            throw new InvalidOperationException($"{route.Name} 通带不足一个倍频程，无法可靠估计电平和 EQ。请检查分频或取消勾选此路。");
        return (low, high);
    }

    private static int Inspect(string id, DataFlow direction, string name)
    {
        using var device = AudioDevices.Open(id, direction);
        CheckSweepDevice(device);
        CheckLevel(device, name);
        using var client = device.AudioClient;
        var format = client.MixFormat;
        if (format.Channels is < 1 or > 2 || format.SampleRate is < 16000 or > 192000)
            throw new InvalidOperationException($"{name} 需要单声道或立体声，采样率为 16～192 kHz。");
        return format.SampleRate;
    }

}
