using System.Runtime.InteropServices;
using AudioDsp.Core;
using NAudio.CoreAudioApi;

namespace AudioDsp.Audio;

internal sealed class RenderWorker : WasapiWorker
{
    private sealed class Stream(InputEndpoint source, int rate, OutputSettings settings, int bufferMs, float gain)
    {
        internal readonly InputEndpoint Source = source;
        internal readonly int Rate = rate;
        internal readonly DspProcessor Dsp = new(rate, settings, buffered: true);
        internal readonly StereoLimiter Limiter = new(rate);
        internal volatile DriftBuffer Buffer = new(source.SampleRate, rate, bufferMs);
        internal volatile float Gain = gain;
        internal volatile bool Ready;
        internal volatile Exception? WriteFailure;

        internal float Read(Span<float> stereo, double timestamp)
        {
            Buffer.Read(stereo, timestamp);
            Dsp.Process(stereo, Gain);
            return Limiter.Process(stereo);
        }
    }

    private readonly CaptureWorker _capture;
    private readonly object _configuration = new();
    private readonly RealtimeSpectrumAnalyzer? _spectrum;
    private OutputSettings _settings;
    private int _bufferMs;
    private float _gain;
    private volatile Stream? _stream;
    private volatile bool _spectrumSource;

    internal RenderWorker(CaptureWorker capture, OutputSettings settings, int bufferMs, float gain,
        RealtimeSpectrumAnalyzer? spectrum = null)
        : base(settings.DeviceId, false, capture)
    {
        _capture = capture;
        _spectrum = spectrum;
        _settings = settings;
        _bufferMs = bufferMs;
        _gain = gain;
    }

    internal bool ReadyForSpectrum => _stream is { Ready: true } stream && ReferenceEquals(stream.Source, _capture.Source);

    internal void SetSpectrumSource(bool enabled) => _spectrumSource = enabled;

    internal void Configure(OutputSettings settings, int bufferMs, float gain)
    {
        lock (_configuration)
        {
            if (_stream is { } stream)
            {
                if (bufferMs != _bufferMs)
                    stream.Buffer = new DriftBuffer(stream.Source.SampleRate, stream.Rate, bufferMs);
                if (settings != _settings)
                    stream.Dsp.Configure(settings);
                stream.Gain = gain;
            }
            _settings = settings;
            _bufferMs = bufferMs;
            _gain = gain;
        }
    }

    internal void Write(InputEndpoint source, ReadOnlySpan<float> stereo, double firstFrameMs)
    {
        var stream = _stream;
        if (stream == null || !ReferenceEquals(source, stream.Source) || stream.WriteFailure != null)
            return;
        try
        {
            stream.Buffer.Write(stereo, firstFrameMs);
        }
        catch (Exception error)
        {
            stream.WriteFailure = error;
        }
    }

    protected override void Pump(AudioClient client, InputEndpoint source, int rate, WaitHandle[] signals)
    {
        var render = client.AudioRenderClient;
        var capacity = client.BufferSize;
        var samples = new float[capacity * 2];
        var timeline = new PlaybackTimeline(client, rate);
        long submitted = capacity;
        Stream stream;
        lock (_configuration)
            _stream = stream = new Stream(source, rate, _settings, _bufferMs, _gain);
        try
        {
            if (Stopping || !ReferenceEquals(source, _capture.Source))
                return;
            render.GetBuffer(capacity);
            render.ReleaseBuffer(capacity, AudioClientBufferFlags.Silent);
            client.Start();
            stream.Ready = true;

            while (WaitHandle.WaitAny(signals, 40) != 0 && ReferenceEquals(source, _capture.Source))
            {
                if (stream.WriteFailure is { } failure)
                    throw new InvalidOperationException("写入输出缓冲失败", failure);
                var available = capacity - client.CurrentPadding;
                if (available <= 0)
                    continue;

                var stereo = samples.AsSpan(0, available * 2);
                PublishPeak(stream.Read(stereo, timeline.Predict(submitted)));
                if (_spectrumSource)
                    _spectrum?.Submit(stereo, rate);
                var address = render.GetBuffer(available);
                var flags = AudioClientBufferFlags.Silent;
                try
                {
                    Marshal.Copy(samples, 0, address, stereo.Length);
                    flags = AudioClientBufferFlags.None;
                }
                finally
                {
                    render.ReleaseBuffer(available, flags);
                }
                submitted += available;
            }
        }
        finally
        {
            _stream = null;
            if (stream.Ready)
                client.Stop();
        }
    }

    internal RouteStatus Snapshot()
    {
        var stream = _stream;
        var id = _settings.Id;
        if (stream == null || !stream.Ready || !ReferenceEquals(stream.Source, _capture.Source))
        {
            var message = _capture.Source == null ? "等待输入" :
                Error is { } error ? $"{error}，正在重试" : "正在连接";
            return new RouteStatus(id, false, message, 0, 0, 0, 0, 0, false);
        }

        var buffer = stream.Buffer;
        var state = stream.Gain == 0 ? "静音" : $"{stream.Rate} Hz";
        return new RouteStatus(id, true, state, TakePeak(), buffer.BufferedMs, buffer.DriftPpm,
            buffer.Underruns, buffer.Overruns, stream.Limiter.TakeClipped(), buffer.AlignmentErrorMs);
    }
}

internal sealed class PlaybackTimeline
{
    private AudioClockClient? clock;
    private readonly ulong frequency;
    private readonly int sampleRate;

    internal PlaybackTimeline(AudioClient client, int rate)
    {
        sampleRate = rate;
        try
        {
            clock = client.AudioClockClient;
            frequency = clock.Frequency;
        }
        catch (COMException) { clock = null; }
    }

    internal double Predict(long submitted)
    {
        if (clock == null || frequency == 0) return double.NaN;
        try
        {
            if (!clock.GetPosition(out ulong position, out ulong timestamp) || position == 0 || timestamp == 0)
                return double.NaN;
            double pendingMs = submitted * 1000.0 / sampleRate - position * 1000.0 / frequency;
            return pendingMs is >= -1 and <= 60 ? timestamp / (double)TimeSpan.TicksPerMillisecond + pendingMs : double.NaN;
        }
        catch (COMException)
        {
            clock = null;
            return double.NaN;
        }
    }
}

internal sealed class StereoLimiter(int sampleRate)
{
    private readonly float _release = 1 - MathF.Exp(-1f / (0.08f * sampleRate));
    private float _gain = 1;
    private int _clipped;

    internal bool TakeClipped() => Interlocked.Exchange(ref _clipped, 0) != 0;

    internal float Process(Span<float> stereo)
    {
        float peak = 0;
        var clipped = false;
        for (var offset = 0; offset < stereo.Length; offset += 2)
        {
            ref var left = ref stereo[offset];
            ref var right = ref stereo[offset + 1];
            var level = Math.Max(Math.Abs(left), Math.Abs(right));
            if (!float.IsFinite(level))
            {
                left = right = 0;
                clipped = true;
                continue;
            }
            _gain += (1 - _gain) * _release;
            if (level > 1)
            {
                _gain = Math.Min(_gain, 1 / level);
                clipped = true;
            }
            left = Math.Clamp(left * _gain, -1, 1);
            right = Math.Clamp(right * _gain, -1, 1);
            peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
        }
        if (clipped)
            Interlocked.Exchange(ref _clipped, 1);
        return peak;
    }
}
