using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioDsp.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioDsp.Audio;

public sealed record CalibrationResult(double DifferenceMs, double Confidence, string Message);

public static partial class DelayCalibration
{
    private static int active;
    private const int AmbientDurationMs = 3000;
    public const int MinimumLevelDb = -54;
    public static int SweepLimitHz(int sampleRate) => Math.Min(20000, (int)Math.Floor(sampleRate * 0.46));
    public static int MaximumLevelDb(bool bassMode) => bassMode ? -18 : -9;
    public static int DefaultLevelDb(bool bassMode) => bassMode ? -36 : -24;

    public static async Task<MicrophoneCheckResult> CheckMicrophoneAsync(string micId,
        IProgress<float>? microphonePeak, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(micId);
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("已有试听、麦克风测试或校准在进行中。");
        try
        {
            return await Task.Run(() =>
            {
                using var microphone = AudioDevices.Open(micId, DataFlow.Capture);
                CheckLevel(microphone, "麦克风");
                using var input = microphone.AudioClient;
                var capture = new Capture(input, 3000, levelOnly: true);
                try
                {
                    RecordMicrophone(input, capture, microphonePeak, cancellationToken);
                    return capture.Check!.Result();
                }
                finally { capture.Clear(); }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref active, 0); }
    }

    private static void RecordMicrophone(AudioClient input, Capture capture, IProgress<float>? peaks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        input.Start();
        try
        {
            long started = Stopwatch.GetTimestamp();
            while (!capture.Complete)
            {
                token.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(started).TotalSeconds > 5)
                    throw new TimeoutException("没有收到足够的录音数据，请检查设备连接和麦克风权限。");
                capture.ReadPackets();
                capture.ReportPeak(peaks);
                if (!capture.Complete) token.WaitHandle.WaitOne(3);
            }
            token.ThrowIfCancellationRequested();
        }
        finally { Stop(input); }
    }

    private static AmbientNoise MeasureAmbient(string micId, IProgress<float>? peaks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var microphone = AudioDevices.Open(micId, DataFlow.Capture);
        CheckSweepDevice(microphone);
        CheckLevel(microphone, "麦克风");
        using var input = microphone.AudioClient;
        var capture = new Capture(input, AmbientDurationMs, trackClock: false);
        try
        {
            RecordMicrophone(input, capture, peaks, token);
            return AmbientNoise.Learn(capture.MonoRecording(), capture.SampleRate, token);
        }
        finally { capture.Clear(); }
    }

    public static async Task PreviewAsync(string deviceId, bool other, bool bassMode, int levelDb, CancellationToken cancellationToken,
        TestSound sound = TestSound.Sweep, int? frequencyHz = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var signal = new CalibrationSignal(bassMode, levelDb);
        await PlayPreviewAsync(deviceId, client => new Output(client, signal, other, sound, frequencyHz),
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task PreviewSweepAsync(OutputSettings output, int lowHz, int highHz, int levelDb,
        CancellationToken cancellationToken, SweepChannel channel = SweepChannel.Stereo)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(output);
        ArgumentException.ThrowIfNullOrWhiteSpace(output.DeviceId);
        var signal = new SweepSignal(lowHz, highHz, levelDb);
        await PlayPreviewAsync(output.DeviceId, client => new Output(client, signal, output, channel),
            cancellationToken, requirePhysicalOutput: true).ConfigureAwait(false);
    }

    private static async Task PlayPreviewAsync(string deviceId, Func<AudioClient, Output> createOutput,
        CancellationToken cancellationToken, bool requirePhysicalOutput = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("已有试听或校准在进行中。");
        try
        {
            await Task.Run(() =>
            {
                using var device = AudioDevices.Open(deviceId, DataFlow.Render);
                if (requirePhysicalOutput) CheckSweepDevice(device);
                CheckLevel(device, "试听设备");
                using var client = device.AudioClient;
                var output = createOutput(client);
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    client.Start();
                    long started = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < output.DurationMs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Pump();
                        cancellationToken.WaitHandle.WaitOne(3);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally { Stop(client); }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref active, 0); }
    }

    private static void CheckLevel(MMDevice device, string role)
    {
        if (DeviceVolume.Read(device) is { } level && (level.Muted || level.Percent == 0))
            throw new InvalidOperationException($"{role}在 Windows 中已静音或音量为零，请调整后重试。");
    }

    private static void CheckSweepDevice(MMDevice device)
    {
        static bool IsVirtual(string name) => InputEndpoint.IsCable(name) ||
            name.Contains("VB-CABLE", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("虚拟", StringComparison.Ordinal);

        if (IsVirtual(device.FriendlyName) || IsVirtual(device.DeviceFriendlyName))
            throw new InvalidOperationException(device.DataFlow == DataFlow.Render
                ? "扫频需要物理播放设备，不能使用虚拟音频线。"
                : "请选择实际麦克风，不能使用 VB-CABLE 等虚拟音频线。");
    }

    public static async Task<SweepResult> MeasureSweepAsync(string micId, OutputSettings output, int lowHz, int highHz,
        int levelDb, IProgress<string>? progress, IProgress<float>? microphonePeak, CancellationToken cancellationToken,
        bool filterAmbient = true, SweepChannel channel = SweepChannel.Stereo)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(micId);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentException.ThrowIfNullOrWhiteSpace(output.DeviceId);
        if (AudioDevices.IdComparer.Equals(micId, output.DeviceId))
            throw new ArgumentException("扫频需要独立的麦克风和播放设备。");
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("已有试听、麦克风测试或校准在进行中。");
        try
        {
            return await Task.Run(() =>
            {
                var signal = new SweepSignal(lowHz, highHz, levelDb);
                if (filterAmbient) progress?.Report("正在采集 3 秒环境底噪，请保持安静。");
                var ambient = filterAmbient ? MeasureAmbient(micId, microphonePeak, cancellationToken) : null;
                return MeasureSweep(micId, output, signal, progress, microphonePeak, cancellationToken, ambient, channel);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref active, 0); }
    }

    private static SweepResult MeasureSweep(string micId, OutputSettings output, SweepSignal signal,
        IProgress<string>? progress, IProgress<float>? microphonePeak, CancellationToken cancellationToken, AmbientNoise? ambient,
        SweepChannel channel = SweepChannel.Stereo)
    {
        progress?.Report("正在准备麦克风和扫频输出，请保持安静。");
        cancellationToken.ThrowIfCancellationRequested();
        using var microphone = AudioDevices.Open(micId, DataFlow.Capture);
        using var device = AudioDevices.Open(output.DeviceId, DataFlow.Render);
        CheckSweepDevice(microphone);
        CheckSweepDevice(device);
        CheckLevel(microphone, "麦克风");
        CheckLevel(device, "扫频输出");
        using var input = microphone.AudioClient;
        using var client = device.AudioClient;
        var capture = new Capture(input, SweepSignal.DurationMs, trackClock: false);
        try
        {
            signal.ValidateRate(capture.SampleRate);
            cancellationToken.ThrowIfCancellationRequested();
            var playback = new Output(client, signal, output, channel);
            progress?.Report((ambient == null ? "" : $"底噪 {ambient.LevelDb:F1} dBFS  ·  ") + "即将播放对数扫频，请勿移动麦克风。");
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                long started = Stopwatch.GetTimestamp();
                input.Start();
                cancellationToken.ThrowIfCancellationRequested();
                client.Start();
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 60)
                    throw new InvalidOperationException("设备启动耗时过长，请确认设备就绪后重试。");

                while (!capture.Complete)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > SweepSignal.DurationMs + 2100)
                        throw new TimeoutException("扫频测量超时，请检查麦克风权限和音频设备连接。");
                    capture.ReadPackets();
                    playback.Pump();
                    capture.ReportPeak(microphonePeak);
                    if (!capture.Complete) cancellationToken.WaitHandle.WaitOne(3);
                }
            }
            finally
            {
                Stop(client);
                Stop(input);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("采集已停止，正在分析扫频响应。");
            var result = signal.Analyze(capture.MonoRecording(), capture.SampleRate, playback.SampleRate, output, cancellationToken, ambient);
            cancellationToken.ThrowIfCancellationRequested();
            return result with { Channel = channel };
        }
        finally { capture.Clear(); }
    }

    public static async Task<CalibrationResult> MeasureAsync(string micId, string referenceDeviceId,
        string otherDeviceId, IProgress<string>? progress, CancellationToken cancellationToken, bool bassMode = false,
        int? levelDb = null, IProgress<float>? microphonePeak = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(micId) || string.IsNullOrWhiteSpace(referenceDeviceId) ||
            string.IsNullOrWhiteSpace(otherDeviceId))
            throw new ArgumentException("请明确选择一个麦克风和两个播放设备。");
        if (AudioDevices.IdComparer.Equals(referenceDeviceId, otherDeviceId) ||
            AudioDevices.IdComparer.Equals(micId, referenceDeviceId) || AudioDevices.IdComparer.Equals(micId, otherDeviceId))
            throw new ArgumentException("校准需要独立的麦克风和两个不同的播放设备。");
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("已有校准在进行中。");

        try
        {
            return await Task.Run(() => Measure(micId, referenceDeviceId, otherDeviceId, progress, cancellationToken,
                bassMode, levelDb, microphonePeak),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref active, 0);
        }
    }

    private static CalibrationResult Measure(string micId, string referenceDeviceId, string otherDeviceId,
        IProgress<string>? progress, CancellationToken cancellationToken, bool bassMode, int? levelDb, IProgress<float>? microphonePeak)
    {
        var signal = new CalibrationSignal(bassMode, levelDb);
        progress?.Report("正在准备麦克风和两路播放设备，请保持安静。");
        cancellationToken.ThrowIfCancellationRequested();
        using var microphone = AudioDevices.Open(micId, DataFlow.Capture);
        using var referenceDevice = AudioDevices.Open(referenceDeviceId, DataFlow.Render);
        using var otherDevice = AudioDevices.Open(otherDeviceId, DataFlow.Render);
        CheckLevel(microphone, "麦克风");
        CheckLevel(referenceDevice, "参考输出");
        CheckLevel(otherDevice, "对比输出");
        using var input = microphone.AudioClient;
        using var first = referenceDevice.AudioClient;
        using var second = otherDevice.AudioClient;
        var capture = new Capture(input, signal.DurationMs);
        var reference = new Output(first, signal, false);
        var other = new Output(second, signal, true);
        try
        {
            progress?.Report(bassMode
                ? "将交替播放三轮低频扫频（40～115 Hz，约 8.5 秒），请勿移动麦克风。"
                : "将交替播放三轮短扫频（250～3500 Hz，约 3.9 秒），请勿移动麦克风。");
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                long started = Stopwatch.GetTimestamp();
                input.Start();
                first.Start();
                second.Start();
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 60)
                    throw new InvalidOperationException("设备启动耗时过长，请确认设备就绪后重试。");

                int reported = 0;
                while (!capture.Complete)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (elapsedMs > signal.DurationMs + 2100)
                        throw new TimeoutException("校准超时，请检查麦克风权限和音频设备连接。");
                    capture.ReadPackets();
                    reference.Pump();
                    other.Pump();
                    capture.ReportPeak(microphonePeak);
                    if (elapsedMs >= 450 && (capture.Stamps.Count == 0 || reference.Stamps.Count == 0 || other.Stamps.Count == 0))
                        throw new InvalidOperationException("预热期间未取得有效采集或播放时间戳，已取消探测。");
                    if (reported < CalibrationSignal.Repeats &&
                        capture.Count >= signal.FrameAt(capture.SampleRate, reported * 2))
                    {
                        reported++;
                        progress?.Report($"正在测量第 {reported} / {CalibrationSignal.Repeats} 轮。");
                    }
                    if (!capture.Complete)
                        cancellationToken.WaitHandle.WaitOne(3);
                }
            }
            finally
            {
                Stop(second);
                Stop(first);
                Stop(input);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("采集已停止，正在核对设备时钟和六次探测峰。");
            var result = signal.Analyze(capture.MonoRecording(), capture.SampleRate,
                CalibrationClock.Fit(capture.Stamps, signal.DurationMs),
                CalibrationClock.Fit(reference.Stamps, signal.DurationMs), reference.SampleRate,
                CalibrationClock.Fit(other.Stamps, signal.DurationMs), other.SampleRate, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            capture.Clear();
        }
    }

    private static WaveFormat Initialize(AudioClient client)
    {
        var format = client.MixFormat;
        var standard = format is WaveFormatExtensible extended ? extended.ToStandardWaveFormat() : format;
        if (standard.Encoding != WaveFormatEncoding.IeeeFloat || format.BitsPerSample != 32 ||
            format.Channels is < 1 or > 2 || format.SampleRate is < 16000 or > 192000 ||
            format.BlockAlign != format.Channels * sizeof(float))
            throw new NotSupportedException("声音测试和校准要求共享模式为单声道或立体声、16～192 kHz 的 32 位浮点混音格式。");
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 80 * TimeSpan.TicksPerMillisecond,
            0, format, Guid.Empty);
        return format;
    }

    private static void Stop(AudioClient client)
    {
        try
        {
            client.Stop();
        }
        catch (COMException)
        {
        }
    }

    private sealed class Output
    {
        private readonly AudioClient client;
        private readonly AudioRenderClient render;
        private readonly AudioClockClient? clock;
        private readonly ulong frequency;
        private readonly int capacity;
        private readonly int channels;
        private readonly float[] samples;
        private int submitted;

        internal int SampleRate { get; }
        internal double DurationMs => samples.Length * 1000d / (channels * SampleRate);
        internal List<(double StreamMs, double CounterMs)> Stamps { get; }

        internal Output(AudioClient client, CalibrationSignal signal, bool other, TestSound? preview = null,
            int? frequencyHz = null)
            : this(client, (rate, channels) => preview is TestSound sound
                ? signal.CreatePreview(rate, channels, other, sound, frequencyHz)
                : signal.CreateOutput(rate, channels, other), trackClock: preview == null)
        {
        }

        internal Output(AudioClient client, SweepSignal signal, OutputSettings output, SweepChannel channel = SweepChannel.Stereo)
            : this(client, (rate, channels) => signal.CreateOutput(rate, channels, output, channel), trackClock: false)
        {
        }

        private Output(AudioClient client, Func<int, int, float[]> createSamples, bool trackClock)
        {
            this.client = client;
            var format = Initialize(client);
            SampleRate = format.SampleRate;
            channels = format.Channels;
            capacity = client.BufferSize;
            render = client.AudioRenderClient;
            Stamps = new(trackClock ? 1500 : 0);
            if (trackClock)
            {
                clock = client.AudioClockClient;
                frequency = clock.Frequency;
                if (frequency == 0)
                    throw new InvalidOperationException("播放设备时钟频率无效。");
            }
            samples = createSamples(SampleRate, channels);
            Write(capacity);
        }

        internal void Pump()
        {
            int padding = client.CurrentPadding;
            if (padding == 0)
                throw new InvalidOperationException("播放缓冲区发生欠载，请关闭高负载程序并重试。");
            if (padding < capacity)
                Write(capacity - padding);

            if (clock == null || !clock.GetPosition(out ulong position, out ulong counter) || counter == 0)
                return;
            double streamMs = position * 1000.0 / frequency;
            if (streamMs >= 180 && (Stamps.Count == 0 || streamMs > Stamps[^1].StreamMs))
                Stamps.Add((streamMs, counter / (double)TimeSpan.TicksPerMillisecond));
        }

        private void Write(int frames)
        {
            int available = Math.Min(frames, samples.Length / channels - submitted);
            int count = available > 0 ? available : frames;
            IntPtr buffer = render.GetBuffer(count);
            var flags = AudioClientBufferFlags.Silent;
            try
            {
                if (available > 0)
                {
                    Marshal.Copy(samples, submitted * channels, buffer, count * channels);
                    submitted += count;
                    flags = AudioClientBufferFlags.None;
                }
            }
            finally
            {
                render.ReleaseBuffer(count, flags);
            }
        }
    }

    private sealed class Capture
    {
        private readonly AudioCaptureClient capture;
        private readonly float[] packet;
        private readonly int channels;
        private readonly int frameLimit;
        private readonly bool trackClock;
        private readonly float[]? right;
        private float peak;
        private int nextLevel;
        private long nextPosition;

        internal int SampleRate { get; }
        internal int Count { get; private set; }
        private float[] Samples { get; }
        internal bool Complete => Count == frameLimit;
        internal MicrophoneCheck? Check { get; }
        internal List<(double StreamMs, double CounterMs)> Stamps { get; }

        internal Capture(AudioClient client, int durationMs, bool levelOnly = false, bool trackClock = true)
        {
            var format = Initialize(client);
            this.trackClock = trackClock && !levelOnly;
            Stamps = new(this.trackClock ? 500 : 0);
            SampleRate = format.SampleRate;
            channels = format.Channels;
            capture = client.AudioCaptureClient;
            packet = new float[client.BufferSize * channels];
            frameLimit = SampleRate * durationMs / 1000;
            Samples = levelOnly ? [] : new float[frameLimit];
            if (levelOnly) Check = new MicrophoneCheck(SampleRate);
            else if (channels == 2) right = new float[frameLimit];
        }

        internal void ReadPackets()
        {
            while (!Complete && capture.GetNextPacketSize() > 0)
            {
                IntPtr buffer = capture.GetBuffer(out int frames, out var flags, out long position, out long counter);
                if (frames == 0)
                    return;
                try
                {
                    bool validPosition = trackClock || (flags & AudioClientBufferFlags.TimestampError) == 0;
                    if (Check == null && Count > 0 && ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0 ||
                        (validPosition && nextPosition >= 0 && position != nextPosition)))
                        throw new InvalidOperationException("麦克风采集出现丢帧，请重新测量。");
                    nextPosition = validPosition ? position + frames : -1;
                    double streamMs = Count * 1000.0 / SampleRate;
                    if (trackClock && streamMs >= 180)
                    {
                        if ((flags & AudioClientBufferFlags.TimestampError) != 0 || counter <= 0)
                            throw new InvalidOperationException("麦克风时间戳无效，无法可靠校准。");
                        Stamps.Add((streamMs, counter / (double)TimeSpan.TicksPerMillisecond));
                    }

                    int count = Math.Min(frames, frameLimit - Count);
                    if ((flags & AudioClientBufferFlags.Silent) == 0)
                    {
                        Marshal.Copy(buffer, packet, 0, count * channels);
                        for (int frame = 0; frame < count; frame++)
                        {
                            for (int channel = 0; channel < channels; channel++)
                            {
                                float sample = packet[frame * channels + channel];
                                if (!float.IsFinite(sample) || (Check == null && Math.Abs(sample) >= 0.99f))
                                    throw new InvalidOperationException("麦克风过载或信号异常。请降低测试音量或麦克风增益。");
                                peak = Math.Max(peak, Math.Abs(sample));
                                if (Check != null) continue;
                                if (channel == 0) Samples[Count + frame] = sample;
                                else right![Count + frame] = sample;
                            }
                            Check?.Add(packet[frame * channels], packet[frame * channels + channels - 1]);
                        }
                    }
                    else if (Check != null)
                    {
                        for (int frame = 0; frame < count; frame++) Check.Add(0, 0);
                    }
                    Count += count;
                }
                finally
                {
                    capture.ReleaseBuffer(frames);
                }
            }
        }

        internal void ReportPeak(IProgress<float>? microphonePeak)
        {
            if (microphonePeak == null || (Count < nextLevel && !Complete)) return;
            microphonePeak.Report(peak);
            peak = 0;
            nextLevel = Count + SampleRate / 15;
        }

        internal float[] MonoRecording() => right == null ? Samples : CombineChannels(Samples, right);

        internal void Clear()
        {
            Array.Clear(Samples);
            if (right != null) Array.Clear(right);
            Array.Clear(packet);
        }
    }

    internal static float[] CombineChannels(float[] left, float[] right)
    {
        double energyLeft = 0, energyRight = 0, cross = 0;
        for (int index = 0; index < left.Length; index++)
        {
            energyLeft += left[index] * left[index];
            energyRight += right[index] * right[index];
            cross += left[index] * right[index];
        }
        if (cross < 0 || Math.Min(energyLeft, energyRight) * 4 < Math.Max(energyLeft, energyRight))
            return energyLeft >= energyRight ? left : right;
        for (int index = 0; index < left.Length; index++)
            left[index] = (left[index] + right[index]) * 0.5f;
        return left;
    }
}
