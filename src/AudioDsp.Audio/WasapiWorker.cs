using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioDsp.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioDsp.Audio;

internal abstract class WasapiWorker : IDisposable
{
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _thread;
    private readonly CaptureWorker? _capture;
    private readonly bool _loopback;
    private volatile bool _stopping;
    private volatile string? _error;
    private float _peak;

    protected WasapiWorker(string deviceId, bool loopback, CaptureWorker? capture)
    {
        DeviceId = deviceId;
        _capture = capture;
        _loopback = loopback;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = capture is null ? "AudioDSP Capture" : "AudioDSP Render",
            Priority = ThreadPriority.AboveNormal
        };
    }

    internal string DeviceId { get; }
    internal string? Error => _error;
    internal void Start() => _thread.Start();
    internal float TakePeak() => Interlocked.Exchange(ref _peak, 0);
    protected bool Stopping => _stopping;
    protected bool IsLoopback => _loopback;

    protected void PublishPeak(float peak)
    {
        var previous = Volatile.Read(ref _peak);
        while (peak > previous)
        {
            var observed = Interlocked.CompareExchange(ref _peak, peak, previous);
            if (observed == previous)
                break;
            previous = observed;
        }
    }

    private void Run()
    {
        try
        {
            while (!_stopping)
            {
                var source = _capture?.Source;
                if (_capture != null && source == null)
                {
                    _stop.WaitOne(20);
                    continue;
                }
                try
                {
                    OpenStream(source, _stop);
                }
                catch (Exception error)
                {
                    _error = error.HResult switch
                    {
                        unchecked((int)0x80070490) or unchecked((int)0x88890004) => "设备已断开",
                        unchecked((int)0x8889000A) => "设备正被独占使用",
                        unchecked((int)0x88890008) => "设备不支持该共享音频格式",
                        unchecked((int)0x80070005) => "设备访问被拒绝，请检查系统权限",
                        unchecked((int)0x80070057) => "设备标识或音频参数无效",
                        _ => error.Message
                    };
                    _stop.WaitOne(2000);
                }
            }
        }
        finally
        {
            lock (_stop)
                _stop.Dispose();
        }
    }

    protected virtual void OpenStream(InputEndpoint? source, WaitHandle stop)
    {
        var flow = source != null || _loopback ? DataFlow.Render : DataFlow.Capture;
        using var device = AudioDevices.Open(DeviceId, flow);
        if (source?.WouldFeedBack(device) == true)
            throw new InvalidOperationException("已阻止音频反馈回环");

        using var ready = new AutoResetEvent(false);
        using var client = device.AudioClient;
        int rate = InitializeStream(client, _loopback, ready);
        if (_stopping || !ReferenceEquals(source, _capture?.Source))
            return;

        _error = null;
        TakePeak();
        Pump(client, source ?? InputEndpoint.FromDevice(device, rate), rate, [_stop, ready]);
    }

    internal static int InitializeStream(AudioClient client, bool loopback, AutoResetEvent ready)
    {
        int rate = EngineSettings.StreamRate(client.MixFormat.SampleRate);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm |
                    AudioClientStreamFlags.SrcDefaultQuality;
        if (loopback)
            flags |= AudioClientStreamFlags.Loopback;
        client.Initialize(AudioClientShareMode.Shared, flags, 20 * TimeSpan.TicksPerMillisecond, 0, format, Guid.Empty);
        client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        return rate;
    }

    protected abstract void Pump(AudioClient client, InputEndpoint source, int rate, WaitHandle[] signals);

    internal virtual void RequestStop()
    {
        lock (_stop)
        {
            if (_stopping)
                return;
            _stopping = true;
            _stop.Set();
        }
    }

    public void Dispose()
    {
        RequestStop();
        _thread.Join(300);
    }
}

internal sealed class CaptureWorker(string deviceId, bool loopback, ILiveMicrophone? microphone = null)
    : WasapiWorker(deviceId, loopback, null)
{
    private readonly LiveInput? live = microphone == null ? null : new LiveInput(microphone);
    internal volatile bool Loudness;
    internal volatile NoiseSettings? Noise;
    private volatile RenderWorker[] _outputs = [];
    private volatile InputEndpoint? _source;
    private volatile TransitionGuard? _guard;

    internal InputEndpoint? Source => _source;
    internal long Discontinuities => _guard?.Discontinuities ?? 0;
    internal long SmoothedCuts => _guard?.SmoothedCuts ?? 0;
    internal void SetOutputs(RenderWorker[] outputs) => _outputs = outputs;
    internal bool Stalled => live?.Stalled == true;

    internal override void RequestStop()
    {
        base.RequestStop();
        live?.Dispose();
    }

    protected override void OpenStream(InputEndpoint? source, WaitHandle stop)
    {
        if (live == null)
        {
            base.OpenStream(source, stop);
            return;
        }
        var input = new InputEndpoint(DeviceId, "手机麦克风", "AudioDSP", null, live.Rate);
        var guard = new TransitionGuard(live.Rate);
        var reducer = new NoiseReducer(live.Rate);
        var loudness = new LoudnessProcessor(live.Rate);
        var samples = new float[2 * (live.Rate / 100)];
        _guard = guard;
        _source = input;
        try
        {
            double nextMs = Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
            while (!Stopping)
            {
                double now = Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
                if (now < nextMs)
                {
                    stop.WaitOne((int)Math.Ceiling(nextMs - now));
                    continue;
                }
                bool stalled = now - nextMs > 40;
                if (stalled) nextMs = now;
                bool gap = live.Read(samples);
                float peak = 0;
                foreach (float sample in samples) peak = Math.Max(peak, Math.Abs(sample));
                PublishPeak(peak);
                guard.Process(samples, gap || stalled);
                reducer.Process(samples, Noise);
                loudness.Process(samples, Loudness);
                Distribute(input, samples, nextMs - 10);
                nextMs += 10;
            }
        }
        finally
        {
            _source = null;
            _guard = null;
            Array.Clear(samples);
        }
    }

    protected override void Pump(AudioClient client, InputEndpoint source, int rate, WaitHandle[] signals)
    {
        var capture = client.AudioCaptureClient;
        var loudness = new LoudnessProcessor(rate);
        var reducer = new NoiseReducer(rate);
        var guard = new TransitionGuard(rate);
        var samples = new float[client.BufferSize * 2];
        bool padIdle = IsLoopback || source.IsVirtualCable;
        bool sameRate = client.MixFormat.SampleRate == rate;
        var idleMs = padIdle ? Math.Max(18, client.DefaultDevicePeriod * 1.8 / TimeSpan.TicksPerMillisecond) : 40;
        var waitMs = (int)Math.Ceiling(idleMs);
        long lastPacket = 0;
        long paddedFrames = 0;
        long nextPosition = -1;
        client.Start();
        _guard = guard;
        _source = source;
        try
        {
            while (WaitHandle.WaitAny(signals, waitMs) != 0)
            {
                while (!Stopping && capture.GetNextPacketSize() > 0)
                {
                    var address = capture.GetBuffer(out var frames, out var flags, out long position, out long counter);
                    if (frames == 0)
                        break;
                    Span<float> stereo;
                    try
                    {
                        stereo = samples.AsSpan(0, frames * 2);
                        if ((flags & AudioClientBufferFlags.Silent) != 0)
                            stereo.Clear();
                        else
                            Marshal.Copy(address, samples, 0, stereo.Length);
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }

                    float peak = 0;
                    foreach (ref var sample in stereo)
                    {
                        if (!float.IsFinite(sample))
                            sample = 0;
                        peak = Math.Max(peak, Math.Abs(sample));
                    }
                    PublishPeak(peak);
                    bool validPosition = sameRate && position > 0 && (flags & AudioClientBufferFlags.TimestampError) == 0;
                    long gap = validPosition && nextPosition >= 0 ? position - nextPosition : 0;
                    bool discontinuity = lastPacket != 0 && ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0 ||
                        gap >= rate / 500 || gap <= -rate / 500);
                    nextPosition = validPosition ? position + frames : -1;
                    guard.Process(stereo, discontinuity);
                    reducer.Process(stereo, Noise);
                    loudness.Process(stereo, Loudness);
                    double timestamp = counter > 0 && (flags & AudioClientBufferFlags.TimestampError) == 0
                        ? counter / (double)TimeSpan.TicksPerMillisecond : double.NaN;
                    Distribute(source, stereo, timestamp);
                    lastPacket = Stopwatch.GetTimestamp();
                    paddedFrames = 0;
                }

                if (!padIdle || lastPacket == 0 || Stopping)
                    continue;

                var elapsedFrames = (long)(Stopwatch.GetElapsedTime(lastPacket).TotalSeconds * rate);
                if (elapsedFrames < rate * idleMs / 1000 || elapsedFrames - paddedFrames < rate / 200)
                    continue;
                PadSilence(source, samples, elapsedFrames - paddedFrames, guard, reducer, loudness);
                paddedFrames = elapsedFrames;
            }
        }
        finally
        {
            _source = null;
            _guard = null;
            client.Stop();
        }
    }

    private void PadSilence(InputEndpoint source, float[] samples, long frames, TransitionGuard guard,
        NoiseReducer reducer, LoudnessProcessor loudness)
    {
        var remaining = (int)Math.Min(frames, source.SampleRate / 10);
        while (remaining > 0)
        {
            var count = Math.Min(remaining, samples.Length / 2);
            var stereo = samples.AsSpan(0, count * 2);
            stereo.Clear();
            guard.Process(stereo);
            reducer.Process(stereo, Noise);
            loudness.Process(stereo, Loudness);
            Distribute(source, stereo);
            remaining -= count;
        }
    }

    private void Distribute(InputEndpoint source, ReadOnlySpan<float> stereo, double firstFrameMs = double.NaN)
    {
        foreach (var output in _outputs)
            output.Write(source, stereo, firstFrameMs);
    }
}
