using AudioDsp.Core;

namespace AudioDsp.Audio;

public static partial class DelayCalibration
{
    private readonly record struct PlaybackTiming(CalibrationClock First, int FirstRate,
        CalibrationClock Second, int SecondRate);

    public static Task<MicrophoneCheckResult> CheckMicrophoneAsync(IRemoteMicrophone phone,
        IProgress<float>? microphonePeak, CancellationToken cancellationToken) =>
        RunPhoneAsync(phone, cancellationToken, () =>
            RecordPhoneAsync(phone, "测试手机麦克风  ·  请正常说话 3 秒", 3000, null, microphonePeak,
                cancellationToken, (recording, rate) =>
                {
                    var check = new MicrophoneCheck(rate);
                    for (int frame = 0; frame < recording.Length; frame++)
                    {
                        if ((frame & 16383) == 0) cancellationToken.ThrowIfCancellationRequested();
                        check.Add(recording[frame], recording[frame]);
                    }
                    var result = check.Result();
                    return result.Peak < 0.0001f
                        ? result with { Message = "手机录音接近静音，请检查麦克风权限，靠近手机正常说话后重试。" }
                        : result;
                }));

    public static Task<CalibrationResult> MeasureAsync(IRemoteMicrophone phone, string referenceDeviceId,
        string otherDeviceId, IProgress<string>? progress, CancellationToken cancellationToken, bool bassMode = false,
        int? levelDb = null, IProgress<float>? microphonePeak = null) =>
        RunPhoneAsync(phone, cancellationToken, () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(referenceDeviceId);
            ArgumentException.ThrowIfNullOrWhiteSpace(otherDeviceId);
            if (AudioDevices.IdComparer.Equals(referenceDeviceId, otherDeviceId))
                throw new ArgumentException("校准需要两个不同的播放设备。");
            string title = bassMode ? "低频延迟  ·  三轮扫频" : "宽频延迟  ·  三轮扫频";
            return RemoteDelay(phone, title, (referenceDeviceId, "参考输出"), (otherDeviceId, "对比输出"),
                bassMode, levelDb, cancellationToken, microphonePeak, progress);
        });

    public static Task<SweepResult> MeasureSweepAsync(IRemoteMicrophone phone, OutputSettings output, int lowHz,
        int highHz, int levelDb, IProgress<string>? progress, IProgress<float>? microphonePeak,
        CancellationToken cancellationToken, bool filterAmbient = true, SweepChannel channel = SweepChannel.Stereo) =>
        RunPhoneAsync(phone, cancellationToken, async () =>
        {
            ArgumentNullException.ThrowIfNull(output);
            ArgumentException.ThrowIfNullOrWhiteSpace(output.DeviceId);
            var signal = new SweepSignal(lowHz, highHz, levelDb);
            signal.ValidateRate(phone.SampleRate);
            AmbientNoise? ambient = null;
            if (filterAmbient)
            {
                progress?.Report("正在用手机采集 3 秒环境底噪，请保持安静。");
                ambient = await RemoteAmbient(phone, "采集环境底噪  ·  3 秒", cancellationToken, microphonePeak)
                    .ConfigureAwait(false);
            }
            string title = $"测量频响  ·  {lowHz}～{highHz} Hz";
            return await RemoteSweep(phone, title, output, signal, cancellationToken, ambient, microphonePeak, progress, channel)
                .ConfigureAwait(false);
        });

    private static async Task<TResult> RunPhoneAsync<TResult>(IRemoteMicrophone phone, CancellationToken token,
        Func<Task<TResult>> measure)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(phone);
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("已有试听、麦克风测试或校准在进行中。");
        try { return await Task.Run(measure, token).ConfigureAwait(false); }
        finally { Volatile.Write(ref active, 0); }
    }

    internal static Task<AmbientNoise> RemoteAmbient(IRemoteMicrophone phone, string title, CancellationToken token,
        IProgress<float>? peaks = null) =>
        RecordPhoneAsync(phone, title, AmbientDurationMs, null, peaks, token,
            (recording, rate) => AmbientNoise.Learn(recording, rate, token));

    private static Task<SweepResult> RemoteSweep(IRemoteMicrophone phone, string title, OutputSettings route,
        SweepSignal signal, CancellationToken token, AmbientNoise? ambient, IProgress<float>? peaks,
        IProgress<string>? progress = null, SweepChannel channel = SweepChannel.Stereo)
    {
        token.ThrowIfCancellationRequested();
        int sampleRate = phone.SampleRate;
        if (ambient != null && ambient.SampleRate != sampleRate)
            throw new InvalidOperationException("手机采样率已变化，请重新采集环境底噪后再扫频。");
        var template = signal.CreateOutput(sampleRate, 1, route);
        int outputRate = 0;
        progress?.Report((ambient == null ? "" : $"底噪 {ambient.LevelDb:F1} dBFS  ·  ") + "即将播放对数扫频，请勿移动手机。");
        return RecordPhoneAsync(phone, title, SweepSignal.DurationMs,
            stop => outputRate = PlayPhoneSweep(route, signal, channel, stop), peaks, token, (recording, rate) =>
            {
                progress?.Report("已收到手机录音，正在对齐扫频并分析频响。");
                var cropped = RemoteAlignment.CropSweep(recording, rate, template, token);
                try { return signal.Analyze(cropped, rate, outputRate, route, token, ambient) with { Channel = channel }; }
                finally { Array.Clear(cropped); }
            });
    }

    private static Task<CalibrationResult> RemoteDelay(IRemoteMicrophone phone, string title,
        (string Id, string Name) reference, (string Id, string Name) other, bool bass, int? db,
        CancellationToken token, IProgress<float>? peaks, IProgress<string>? progress = null)
    {
        var signal = new CalibrationSignal(bass, db);
        PlaybackTiming timing = default;
        progress?.Report($"即将测量{(bass ? "低频" : "宽频")}延迟，请保持安静，勿移动手机。");
        return RecordPhoneAsync(phone, title, signal.DurationMs,
            stop => timing = PlayPhoneDelay(reference, other, signal, stop), peaks, token, (recording, rate) =>
            {
                progress?.Report("已收到手机录音，正在核对播放时钟和六次探测峰。");
                return signal.AnalyzeRemote(recording, rate, timing.First, timing.FirstRate, timing.Second,
                    timing.SecondRate, token);
            });
    }

    private static async Task<TResult> RecordPhoneAsync<TResult>(IRemoteMicrophone phone, string title, int durationMs,
        Action<CancellationToken>? play, IProgress<float>? peaks, CancellationToken token,
        Func<float[], int, TResult> analyze)
    {
        token.ThrowIfCancellationRequested();
        int rate = phone.SampleRate;
        if (rate is < 16000 or > 192000)
            throw new InvalidOperationException("手机麦克风尚未连接或采样率无效，请检查连接。");
        var recording = await phone.RecordAsync(title, durationMs, stop =>
        {
            token.ThrowIfCancellationRequested();
            stop.ThrowIfCancellationRequested();
            if (play != null) play(stop);
            else if (stop.WaitHandle.WaitOne(durationMs)) stop.ThrowIfCancellationRequested();
        }, token).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(recording);
        try
        {
            token.ThrowIfCancellationRequested();
            if (phone.SampleRate != rate || recording.Length < rate * durationMs / 1000 || recording.Length > rate * 16)
                throw new InvalidOperationException("手机录音长度或采样率无效，请重新测量。");
            float peak = 0;
            for (int frame = 0; frame < recording.Length; frame++)
            {
                if ((frame & 16383) == 0) token.ThrowIfCancellationRequested();
                if (!float.IsFinite(recording[frame])) throw new InvalidOperationException("手机录音包含异常采样值。");
                peak = Math.Max(peak, Math.Abs(recording[frame]));
            }
            peaks?.Report(peak);
            token.ThrowIfCancellationRequested();
            var result = analyze(recording, rate);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { Array.Clear(recording); }
    }
}
