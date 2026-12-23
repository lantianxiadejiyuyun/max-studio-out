using AudioDsp.Core;

namespace AudioDsp.Audio;

public sealed class AudioEngine : IDisposable
{
    private sealed record Route(string Id, RenderWorker? Worker, string Message)
    {
        internal RouteStatus Snapshot() => Worker?.Snapshot() ??
            new RouteStatus(Id, false, Message, 0, 0, 0, 0, 0, false);
    }

    private CaptureWorker? _capture;
    private Route[] _routes = [];
    private EngineSettings? _settings;
    private SourceVolume? _sourceVolume;
    private RealtimeSpectrumAnalyzer? _spectrum;
    private bool _disposed;

    public static DeviceInfo[] Enumerate() => AudioDevices.Enumerate();

    public void SetSourceVolume(SourceVolume? level)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sourceVolume == level) return;
        _sourceVolume = level;
        if (_settings == null || _settings.VolumeMode == VolumeMode.Manual) return;
        bool solo = _settings.Outputs.Any(output => output.Enabled && output.Solo);
        float master = Routing.Master(_settings, level).Gain;
        for (int index = 0; index < _routes.Length; index++)
        {
            var output = _settings.Outputs[index];
            _routes[index].Worker?.Configure(output, _settings.BufferMs, RouteGain(output, solo, master));
        }
    }

    private static float RouteGain(OutputSettings output, bool solo, float master) =>
        output.Muted || (solo && !output.Solo) ? 0 : master;

    public void Start(EngineSettings settings, ILiveMicrophone? microphone = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Routing.Validate(settings, starting: true);
        if ((settings.InputId == Routing.PhoneId) != (microphone != null))
            throw new InvalidOperationException("手机麦克风未连接或与所选音源不符。");
        if (_settings?.InputId == Routing.PhoneId) Stop();
        Apply(settings, microphone);
    }

    public void Update(EngineSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_settings == null)
            return;
        Routing.Validate(settings);
        Apply(settings);
    }

    private void Apply(EngineSettings settings, ILiveMicrophone? microphone = null)
    {
        if (_settings?.Loopback != settings.Loopback ||
            !AudioDevices.IdComparer.Equals(_settings.InputId, settings.InputId))
            Stop();

        if (_capture == null && !string.IsNullOrWhiteSpace(settings.InputId))
        {
            if (settings.InputId == Routing.PhoneId && microphone == null)
                throw new InvalidOperationException("请先连接手机麦克风，再启动输出。");
            _capture = new CaptureWorker(settings.InputId, settings.Loopback, microphone)
            {
                Loudness = settings.Loudness, Noise = settings.Noise
            };
            _capture.Start();
        }
        else if (_capture != null)
        {
            _capture.Loudness = settings.Loudness;
            _capture.Noise = settings.Noise;
        }

        var solo = settings.Outputs.Any(output => output.Enabled && output.Solo);
        var master = Routing.Master(settings, _sourceVolume).Gain;
        _spectrum ??= new RealtimeSpectrumAnalyzer();
        var devices = new HashSet<string>(AudioDevices.IdComparer);
        var retained = _routes.Where(route => route.Worker != null)
            .ToDictionary(route => route.Id, route => route.Worker!);
        var routes = new List<Route>(settings.Outputs.Length);
        var start = new List<RenderWorker>();
        foreach (var output in settings.Outputs)
        {
            var reason = !output.Enabled ? "已停用" :
                string.IsNullOrWhiteSpace(output.DeviceId) ? "未选择设备" :
                AudioDevices.IdComparer.Equals(settings.InputId, output.DeviceId) ? "已阻止音频反馈回环" :
                !devices.Add(output.DeviceId) ? "设备已用于其他输出" : null;
            if (_capture == null || reason != null)
            {
                routes.Add(new Route(output.Id, null, reason ?? "等待输入"));
                continue;
            }

            var gain = RouteGain(output, solo, master);
            if (retained.TryGetValue(output.Id, out var worker) &&
                AudioDevices.IdComparer.Equals(worker.DeviceId, output.DeviceId))
            {
                retained.Remove(output.Id);
                worker.Configure(output, settings.BufferMs, gain);
            }
            else
            {
                worker = new RenderWorker(_capture, output, settings.BufferMs, gain, _spectrum);
                start.Add(worker);
            }
            routes.Add(new Route(output.Id, worker, ""));
        }

        foreach (var worker in retained.Values)
            worker.RequestStop();
        _routes = routes.ToArray();
        _settings = settings;
        _capture?.SetOutputs(_routes.Select(route => route.Worker).OfType<RenderWorker>().ToArray());
        foreach (var worker in retained.Values)
            worker.Dispose();
        foreach (var worker in start)
            worker.Start();
        SelectSpectrumSource();
    }

    private void SelectSpectrumSource()
    {
        var active = _routes.Select(route => route.Worker)
            .OfType<RenderWorker>()
            .FirstOrDefault(worker => worker.ReadyForSpectrum);
        foreach (var worker in _routes.Select(route => route.Worker).OfType<RenderWorker>())
            worker.SetSpectrumSource(ReferenceEquals(worker, active));
    }

    public EngineStatus Snapshot()
    {
        if (_settings == null)
            return new EngineStatus(false, "已停止", 0, 0, []);

        var routes = Array.ConvertAll(_routes, route => route.Snapshot());
        SelectSpectrumSource();
        var source = _capture?.Source;
        var active = routes.Count(route => route.Active);
        var message = _capture == null ? "请选择输入设备" :
            _capture.Error is { } error ? $"输入异常，正在重试 · {error}" :
            source == null ? "正在连接输入" :
            _capture.Stalled ? "未收到手机音频，请检查网络和手机页面。" :
            Routing.Master(_settings, _sourceVolume).Muted ? "主音量已静音" :
            active == 0 ? "等待可用输出" :
            $"{(_settings.Loopback ? "回采" : "采集")}中 · {active} 路输出";
        var peaks = _spectrum?.TakePeaks() ?? (0d, 0d);
        var spectrum = _spectrum?.SnapshotChannels() ??
            (Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray(),
             Enumerable.Repeat(RealtimeSpectrumInfo.FloorDb, RealtimeSpectrumInfo.BinCount).ToArray());
        return new EngineStatus(true, message, _capture?.TakePeak() ?? 0, source?.SampleRate ?? 0, routes,
            _capture?.Discontinuities ?? 0, _capture?.SmoothedCuts ?? 0)
        {
            SpectrumDb = spectrum.Left.Zip(spectrum.Right, Math.Max).ToArray(),
            LeftSpectrumDb = spectrum.Left,
            RightSpectrumDb = spectrum.Right,
            LeftPeak = peaks.Left,
            RightPeak = peaks.Right
        };
    }

    public void Stop()
    {
        _capture?.SetOutputs([]);
        _capture?.RequestStop();
        foreach (var route in _routes)
            route.Worker?.RequestStop();
        foreach (var route in _routes)
            route.Worker?.Dispose();
        _capture?.Dispose();
        _capture = null;
        _routes = [];
        _settings = null;
        _spectrum?.Dispose();
        _spectrum = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
