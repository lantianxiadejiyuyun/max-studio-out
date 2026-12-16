using AudioDsp.Audio;
using Microsoft.AspNetCore.Http;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AudioDsp.Phone;

public sealed record PhoneStatus(bool Connected, bool Ended, int SampleRate, int Processing, float Peak);

public sealed partial class PhoneSession : IRemoteMicrophone
{
    private enum Connection { Pairing, Connected, Reconnecting, Paused, Ended }

    private sealed class Recording(int id, string title, int durationMs, CancellationTokenSource stop)
    {
        internal readonly int Id = id;
        internal readonly string Title = title;
        internal readonly int DurationMs = durationMs;
        internal readonly CancellationTokenSource Stop = stop;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<float[]> Audio = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Finished;
        internal bool UploadStarted;
    }

    private readonly object gate = new();
    private Connection connection = Connection.Pairing;
    private long lastContact;
    private long lastFailedCode;
    private int failedCodes;
    private int sequence;
    private int processing;
    private float peak;
    private string? sessionKey;
    private string? pendingJoin;
    private Recording? round;
    public int SampleRate { get; private set; }
    public bool Reconnecting
    {
        get { lock (gate) return RefreshConnection() is Connection.Reconnecting or Connection.Paused; }
    }

    public PhoneStatus Status
    {
        get
        {
            lock (gate)
            {
                var state = RefreshConnection();
                return new PhoneStatus(state == Connection.Connected, state == Connection.Ended, SampleRate, processing, peak);
            }
        }
    }

    private void StopActivity()
    {
        peak = 0;
        live?.Dispose();
        if (round != null && !round.Stop.IsCancellationRequested) _ = round.Stop.CancelAsync();
    }

    private void Disconnect()
    {
        connection = Connection.Ended;
        sessionKey = null;
        pendingJoin = null;
        StopActivity();
    }

    private Connection RefreshConnection()
    {
        if (connection == Connection.Ended) return connection;
        if (connection == Connection.Pairing)
        {
            if (clock.GetElapsedTime(createdAt) >= TimeSpan.FromMinutes(10)) Disconnect();
        }
        else
        {
            var elapsed = clock.GetElapsedTime(lastContact);
            if (elapsed >= TimeSpan.FromSeconds(90)) Disconnect();
            else if (connection == Connection.Connected && elapsed >= TimeSpan.FromSeconds(6))
            {
                connection = Connection.Reconnecting;
                StopActivity();
            }
        }
        return connection;
    }

    private bool Expired()
    {
        lock (gate) return RefreshConnection() == Connection.Ended;
    }

    private void EnsureAvailable()
    {
        if (RefreshConnection() != Connection.Connected)
            throw new InvalidOperationException("手机未连接，请先恢复连接或重新扫码。");
        if (round != null || live != null)
            throw new InvalidOperationException("正在使用手机麦克风。");
    }

    private static int Integer(HttpRequest request, string key) =>
        int.TryParse(request.Query[key], NumberStyles.None, CultureInfo.InvariantCulture, out int result) ? result : -1;

    private static bool Matches(string supplied, string key) =>
        CryptographicOperations.FixedTimeEquals(MemoryMarshal.AsBytes(supplied.AsSpan()), MemoryMarshal.AsBytes(key.AsSpan()));

    private void Authenticate(HttpRequest request)
    {
        if (RefreshConnection() == Connection.Ended || sessionKey == null || !Matches(request.Headers["X-Pair"].ToString(), sessionKey))
            throw new BadHttpRequestException("配对已失效。", 403);
        pendingJoin = null;
    }

    private void AuthenticatePairing(HttpRequest request)
    {
        string supplied = request.Headers["X-Pair"].ToString();
        if (RefreshConnection() != Connection.Pairing)
        {
            if (pendingJoin != null && Matches(request.Headers["X-Join-Id"].ToString(), pendingJoin) &&
                (Matches(supplied, pairingToken) || Matches(supplied, PairingCode))) return;
            throw new BadHttpRequestException("配对已失效。", 403);
        }
        if (Matches(supplied, pairingToken)) return;
        if (clock.GetElapsedTime(lastFailedCode) >= TimeSpan.FromMinutes(1)) failedCodes = 0;
        if (failedCodes >= 5)
            throw new BadHttpRequestException("配对码错误次数过多，请稍后重试或重新扫码。", 429);
        if (Matches(supplied, PairingCode)) return;
        lastFailedCode = clock.GetTimestamp();
        failedCodes++;
        throw new BadHttpRequestException("配对码无效。", 403);
    }

    private object Command(HttpRequest request)
    {
        lock (gate)
        {
            bool joining = request.Path.Value == "/join";
            if (joining) AuthenticatePairing(request);
            else Authenticate(request);
            if (joining || request.Path.Value == "/resume")
            {
                int rate = Integer(request, "rate");
                int effects = Integer(request, "processing");
                if (rate is < 16000 or > 96000 || effects is < 0 or > 2)
                    throw new BadHttpRequestException("采样格式无效。");
                if (joining && sessionKey == null)
                {
                    sessionKey = NewKey();
                    string attempt = request.Headers["X-Join-Id"].ToString();
                    pendingJoin = attempt.Length == 64 && attempt.All(Uri.IsHexDigit) ? attempt : null;
                }
                else StopActivity();
                SampleRate = rate;
                processing = effects;
                lastContact = clock.GetTimestamp();
                connection = Connection.Connected;
                return new { key = sessionKey };
            }
            switch (request.Path.Value)
            {
                case "/poll":
                    if (connection == Connection.Paused)
                        throw new BadHttpRequestException("请先恢复手机麦克风授权。", 409);
                    if (!float.TryParse(request.Query["peak"], NumberStyles.Float, CultureInfo.InvariantCulture,
                        out float value) || !float.IsFinite(value) || value is < 0 or > 1)
                        throw new BadHttpRequestException("电平无效。");
                    peak = value;
                    lastContact = clock.GetTimestamp();
                    connection = Connection.Connected;
                    if (live != null) return new { state = "live", id = live.Id, title = "正在向 AudioDSP 实时传送麦克风声音" };
                    if (round == null || round.Stop.IsCancellationRequested)
                        return new { state = "idle", id = 0, title = "已连接，等待电脑使用麦克风" };
                    return new
                    {
                        state = round.Finished ? "finish" : "record",
                        id = round.Id,
                        title = round.Title
                    };
                case "/ready":
                    if (round == null || round.Stop.IsCancellationRequested || round.Id != Integer(request, "id") ||
                        !round.Ready.TrySetResult())
                        throw new BadHttpRequestException("测量轮次不匹配。", 409);
                    lastContact = clock.GetTimestamp();
                    break;
                case "/pause":
                    if (connection == Connection.Paused) break;
                    connection = Connection.Paused;
                    lastContact = clock.GetTimestamp();
                    StopActivity();
                    break;
                case "/leave":
                    Disconnect();
                    ended.Cancel();
                    break;
                default:
                    throw new BadHttpRequestException("未知请求。", 404);
            }
            return new { };
        }
    }

    private async Task<object> ReadAudioAsync(HttpRequest request, CancellationToken aborted)
    {
        int frames = Integer(request, "frames");
        Recording current;
        CancellationToken recording;
        lock (gate)
        {
            Authenticate(request);
            if (round is not { Finished: true, UploadStarted: false } || round.Stop.IsCancellationRequested ||
                round.Id != Integer(request, "id"))
                throw new BadHttpRequestException("录音轮次无效。", 409);
            if (Integer(request, "rate") != SampleRate || frames < SampleRate * round.DurationMs / 1000 ||
                frames > SampleRate * 16 || request.ContentLength != frames * sizeof(float) ||
                request.ContentType != "application/octet-stream")
                throw new BadHttpRequestException("手机录音长度或格式无效。");
            current = round;
            recording = current.Stop.Token;
            current.UploadStarted = true;
            lastContact = clock.GetTimestamp();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted, recording);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var bytes = new byte[frames * sizeof(float)];
        try
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = await request.Body.ReadAsync(bytes.AsMemory(offset), timeout.Token).ConfigureAwait(false);
                if (count == 0) throw new BadHttpRequestException("手机录音不完整。");
                offset += count;
                lock (gate)
                {
                    if (current != round || recording.IsCancellationRequested || RefreshConnection() != Connection.Connected)
                        throw new BadHttpRequestException("测量已停止。", 409);
                    lastContact = clock.GetTimestamp();
                    if (offset == bytes.Length)
                        current.Audio.SetResult(MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray());
                }
            }
            return new { };
        }
        catch
        {
            lock (gate)
            {
                if (current == round && !recording.IsCancellationRequested)
                    current.Audio.TrySetException(new InvalidOperationException("手机录音上传中断，请重新测量。"));
            }
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task<float[]> RecordAsync(string title, int durationMs, Action<CancellationToken> play, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Recording current;
        lock (gate)
        {
            EnsureAvailable();
            if (durationMs is <= 0 or > 16000) throw new ArgumentOutOfRangeException(nameof(durationMs));
            round = current = new Recording(++sequence, title, durationMs,
                CancellationTokenSource.CreateLinkedTokenSource(ended.Token, token));
        }
        using var stop = current.Stop;
        bool returned = false;
        try
        {
            await current.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5), stop.Token).ConfigureAwait(false);
            await Task.Run(() => play(stop.Token), stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            lock (gate) current.Finished = true;
            var samples = await current.Audio.Task.WaitAsync(TimeSpan.FromSeconds(14), stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            if (samples.Any(value => !float.IsFinite(value) || Math.Abs(value) >= 0.99f))
                throw new InvalidOperationException("手机麦克风过载或录音异常，请降低测试音量。");
            returned = true;
            return samples;
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException("等待手机录音超时，请保持屏幕常亮，检查 Wi-Fi 和麦克风权限。", error);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && stop.IsCancellationRequested)
        {
            throw new InvalidOperationException("手机连接中断，测量已停止。请恢复连接后重新测量。", error);
        }
        finally
        {
            lock (gate)
            {
                if (current == round) round = null;
                if (!returned && current.Audio.Task.IsCompletedSuccessfully) Array.Clear(current.Audio.Task.Result);
            }
        }
    }
}
