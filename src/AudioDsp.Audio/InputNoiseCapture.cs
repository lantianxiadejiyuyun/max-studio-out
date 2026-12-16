using AudioDsp.Core;
using NAudio.CoreAudioApi;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AudioDsp.Audio;

public static class InputNoiseCapture
{
    public static async Task<NoiseProfile> LearnPhoneAsync(IRemoteMicrophone microphone, IProgress<double>? progress,
        CancellationToken token)
    {
        int rate = microphone.SampleRate;
        var samples = await microphone.RecordAsync("采集手机底噪  ·  3 秒", 3000, stop =>
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 3000)
            {
                if (stop.WaitHandle.WaitOne(50)) stop.ThrowIfCancellationRequested();
                progress?.Report(Math.Min(1, timer.ElapsedMilliseconds / 3000d));
            }
        }, token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                if (samples.Length < 3 * rate || microphone.SampleRate != rate)
                    throw new InvalidOperationException("手机录音不完整或采样率已变化，请重新采集。");
                var converter = new MonoConverter(rate);
                var stereo = new float[6 * converter.Rate];
                try
                {
                    int count = 0;
                    int offset = (samples.Length - 3 * rate) / 2;
                    for (int frame = 0; frame < 3 * rate; frame += rate / 5)
                    {
                        token.ThrowIfCancellationRequested();
                        int length = Math.Min(rate / 5, 3 * rate - frame);
                        count += converter.Convert(samples.AsSpan(offset + frame, length), stereo.AsSpan(count));
                    }
                    return NoiseReducer.Learn(stereo.AsSpan(0, count), Routing.PhoneId, false, converter.Rate, token);
                }
                finally { Array.Clear(stereo); }
            }, token).ConfigureAwait(false);
        }
        finally { Array.Clear(samples); }
    }

    public static Task<NoiseProfile> LearnAsync(string inputId, bool loopback, IProgress<double>? progress,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputId);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var device = AudioDevices.Open(inputId, loopback ? DataFlow.Render : DataFlow.Capture);
            using var ready = new AutoResetEvent(false);
            using var client = device.AudioClient;
            int rate = WasapiWorker.InitializeStream(client, loopback, ready);
            var samples = new float[3 * rate * 2];
            try
            {
                Record(client, ready, samples, progress, token);
                token.ThrowIfCancellationRequested();
                return NoiseReducer.Learn(samples, inputId, loopback, rate, token);
            }
            finally { Array.Clear(samples); }
        }, token);
    }

    private static void Record(AudioClient client, AutoResetEvent ready, float[] samples,
        IProgress<double>? progress, CancellationToken token)
    {
        WaitHandle[] signals = [token.WaitHandle, ready];
        var capture = client.AudioCaptureClient;
        int count = 0;
        int nextReport = 0;
        token.ThrowIfCancellationRequested();
        client.Start();
        try
        {
            long started = Stopwatch.GetTimestamp();
            while (count < samples.Length)
            {
                WaitHandle.WaitAny(signals, 60);
                token.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(started).TotalSeconds > 5)
                    throw new TimeoutException(count == 0
                        ? "音源没有发送数据。可播放一段只有底噪的片段，数字静音时无需降噪。"
                        : "音源未连续发送 3 秒音频。请检查设备连接，重新采集。");
                while (count < samples.Length && capture.GetNextPacketSize() > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var address = capture.GetBuffer(out int frames, out var flags, out _, out _);
                    if (frames == 0) break;
                    try
                    {
                        if (count > 0 && (flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                            throw new InvalidOperationException("采集时发生音频中断，请重新采集底噪。");
                        int length = Math.Min(samples.Length - count, frames * 2);
                        if ((flags & AudioClientBufferFlags.Silent) == 0)
                            Marshal.Copy(address, samples, count, length);
                        count += length;
                    }
                    finally { capture.ReleaseBuffer(frames); }
                    if (count >= nextReport || count == samples.Length)
                    {
                        progress?.Report((double)count / samples.Length);
                        nextReport = count + samples.Length / 60;
                    }
                }
            }
        }
        finally { client.Stop(); }
    }
}
