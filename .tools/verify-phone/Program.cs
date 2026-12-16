using AudioDsp.Phone;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

int checks = 0;
void Expect(bool condition, string title)
{
    if (!condition) throw new Exception(title);
    Console.WriteLine("PASS " + title);
    checks++;
}

if (args.Contains("--browser"))
{
    await using var server = await PhoneSession.StartAsync(IPAddress.Loopback);
    var child = new ProcessStartInfo("node.exe")
    {
        ArgumentList = { Path.GetFullPath(".tools/verify-phone/edge.cjs") },
        WorkingDirectory = File.Exists(".tools/verify-phone/tone.wav") ? AppContext.BaseDirectory : Environment.CurrentDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true
    };
    using var node = Process.Start(child)!;
    await node.StandardInput.WriteLineAsync(Convert.ToBase64String(server.CreateQrPng()));
    bool manual = args.Contains("--pin");
    if (manual) await node.StandardInput.WriteLineAsync(server.PairingCode);
    node.StandardInput.Close();
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    while (!server.Status.Connected && !node.HasExited) await Task.Delay(80, stop.Token);
    Expect(server.Status.Connected && !server.LiveActive,
        $"Edge joined with {(manual ? "manual PIN" : "QR")} and a virtual microphone, initially idle");
    int expectedFrames = (int)Math.Round(server.SampleRate * 0.032);
    int blocks = 0, browserGaps = 0;
    float maximum = 0;
    var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (server.BeginLive((samples, gap) =>
    {
        if (samples.Length != expectedFrames)
            received.TrySetException(new Exception($"Unexpected live block size {samples.Length}"));
        foreach (float sample in samples.Span) maximum = Math.Max(maximum, Math.Abs(sample));
        if (gap) browserGaps++;
        if (++blocks == 12) received.TrySetResult();
    }))
    {
        await received.Task.WaitAsync(TimeSpan.FromSeconds(3), stop.Token);
        Expect(server.LiveActive && maximum is > 0.01f and <= 1,
            $"Edge live PCM, {blocks} blocks of {expectedFrames} frames, peak {maximum:F3}, {browserGaps} gaps");
    }
    Expect(!server.LiveActive && server.Status.Connected, "live stopped before calibration");
    await Task.Delay(300, stop.Token);
    foreach (var (duration, name) in new[]
    {
        (3000, "1 / 3   采集环境底噪  ·  3 秒"),
        (5500, "2 / 3   输出 01  ·  音量与 EQ"),
        (3900, "3 / 3   输出 01 ＋ 输出 03  ·  宽频延迟")
    })
    {
        var samples = await server.RecordAsync(name, duration, token => token.WaitHandle.WaitOne(duration), stop.Token);
        Expect(samples.Length >= duration * server.SampleRate / 1000 && samples.Max(Math.Abs) > 0.01,
            $"{duration} ms browser PCM received with peak {samples.Max(Math.Abs):F3}, {samples.Length} samples");
        Array.Clear(samples);
    }
    await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
    if (node.ExitCode != 0) Console.Error.WriteLine($"Edge exit {node.ExitCode}, {server.Status}, reconnecting={server.Reconnecting}");
    Expect(node.ExitCode == 0 && server.Status.Ended, "browser stop released microphone and closed session");
    return;
}

try { await using var rejected = await PhoneSession.StartAsync(IPAddress.Any); throw new Exception("wildcard accepted"); }
catch (ArgumentException) { Expect(true, "wildcard refused"); }
var clock = new ManualClock();
await using var phone = await PhoneSession.StartAsync(IPAddress.Loopback, clock, default);
string token = new Uri(phone.PairingLink).Fragment[1..];
using var client = CreateClient(phone);
static HttpClient CreateClient(PhoneSession session) => new(new HttpClientHandler
{
    UseProxy = false,
    ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
        certificate?.GetCertHashString(HashAlgorithmName.SHA256) == session.Fingerprint
}) { BaseAddress = new Uri(session.Address), Timeout = TimeSpan.FromSeconds(12) };

static async Task<HttpResponseMessage> Send(HttpClient peer, string url, string id, HttpContent? body = null,
    string? origin = null, string? host = null)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body };
    if (host != null) request.Headers.Host = host;
    if (origin != "") request.Headers.Add("Origin", origin ?? peer.BaseAddress!.GetLeftPart(UriPartial.Authority));
    request.Headers.Add("X-Pair", id);
    return await peer.SendAsync(request);
}
async Task<string> Post(string url, string id, int code = 200, byte[]? content = null, string? origin = null,
    string? host = null, string type = "application/octet-stream", HttpClient? peer = null)
{
    using var body = content == null ? null : new ByteArrayContent(content);
    if (body != null) body.Headers.ContentType = new(type);
    using var response = await Send(peer ?? client, url, id, body, origin, host);
    Expect((int)response.StatusCode == code, $"{url} returned {response.StatusCode}, expected {code}");
    return await response.Content.ReadAsStringAsync();
}
async Task<JsonElement> Poll(string key)
{
    var json = await Post("poll?peak=0.2", key);
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
}
using var home = await client.GetAsync("/");
var page = await home.Content.ReadAsStringAsync();
Expect(home.Headers.GetValues("Referrer-Policy").Single() == "same-origin", "same-origin referrer policy");
Expect(page.Contains("手机麦克风") && !page.Contains(token) && !page.Contains(phone.PairingCode), "HTML without credentials");
Expect((await client.GetStringAsync("phone.js")).Contains("getUserMedia"), "phone JS");
Expect((await client.GetStringAsync("capture.js")).Contains("AudioWorkletProcessor"), "worklet loaded");
Expect((await client.GetAsync("other")).StatusCode == HttpStatusCode.NotFound, "only three assets");
const string join = "join?rate=48000&processing=0";
const string resume = "resume?rate=48000&processing=0";
Expect(phone.PairingCode.Length == 8 && phone.PairingCode.All(char.IsAsciiDigit), "eight-digit PIN");
Expect(!phone.Status.Connected && !phone.Reconnecting && !phone.LiveActive, "waiting for pairing");
await Post(join, token, 403, origin: "");
await Post(join, token, 403, origin: "null");
await Post(join, token, 403, origin: "https://example.com");
await Post(join, token, 403, host: "localhost");
await Post("join?rate=5&processing=0", token, 400);
await Post(resume, token, 403);
string wrong = phone.PairingCode == "00000000" ? "00000001" : "00000000";
for (int attempt = 0; attempt < 5; attempt++) await Post(join, wrong, 403);
await Post(join, phone.PairingCode, 429);
using var connection = JsonDocument.Parse(await Post(join, token));
string key = connection.RootElement.GetProperty("key").GetString()!;
Expect(key != token && phone.Status.Connected && phone.SampleRate == 48000, "QR works during PIN cooldown, session rotated");
await Post(join, token, 403);
await Post(join, phone.PairingCode, 403);
await Post(resume, token, 403);
await Post(resume, phone.PairingCode, 403);
await Post("resume?rate=96001&processing=0", key, 400);
await Post("resume?rate=48000&processing=3", key, 400);
await Post("pause", token, 403);
await Post("leave", phone.PairingCode, 403);
await Post("poll?peak=0", token, 403);
await Post("poll?peak=NaN", key, 400);
await Post("ready?id=0", key, 409);
Expect((await Poll(key)).GetProperty("state").GetString() == "idle" && phone.Status.Peak == 0.2f, "idle with peak");
int started = 0;
var capture = phone.RecordAsync("测试", 100, _ => Interlocked.Increment(ref started), default);
var poll = await Poll(key);
Expect(poll.GetProperty("state").GetString() == "record" && poll.GetProperty("id").GetInt32() == 1 &&
    started == 0, "no playback before ready");
await Post("ready?id=3", key, 409);
await Post("ready?id=1", key);
await Task.Delay(40);
Expect((await Poll(key)).GetProperty("state").GetString() == "finish" && started == 1, "after handshake");
await Post("ready?id=1", key, 409);
const string audio = "audio?id=1&rate=48000&frames=4800";
var floats = Enumerable.Repeat(0.325f, 4800).ToArray();
var pcm = new byte[floats.Length * sizeof(float)];
Buffer.BlockCopy(floats, 0, pcm, 0, pcm.Length);
await Post("audio?id=2&rate=48000&frames=4800", key, 409, pcm);
await Post("audio?id=1&rate=48000&frames=99999999", key, 400, pcm);
await Post("audio?id=1&rate=44100&frames=4800", key, 400, pcm);
await Post(audio, key, 400, pcm[..124]);
await Post(audio, key, 200, pcm);
Expect((await capture).SequenceEqual(floats), "bit-exact PCM");
await Post(audio, key, 409, pcm);
using var cancellation = new CancellationTokenSource();
var cancelled = phone.RecordAsync("停止", 1000, _ => Interlocked.Increment(ref started), cancellation.Token);
cancellation.Cancel();
try { await cancelled; throw new Exception("cancel missing"); }
catch (OperationCanceledException) { Expect(started == 1, "cancel before playback"); }
var overload = phone.RecordAsync("过载", 100, _ => { }, default);
await Post("ready?id=3", key);
await Task.Delay(50);
BitConverter.GetBytes(float.NaN).CopyTo(pcm, 0);
await Post("audio?id=3&rate=48000&frames=4800", key, 200, pcm);
try { await overload; throw new Exception("NaN accepted"); }
catch (InvalidOperationException error) { Expect(error.Message.Contains("过载"), "corrupt audio rejected"); }

var interrupted = phone.RecordAsync("暂停", 100, playback => playback.WaitHandle.WaitOne(9000), default);
await Post("ready?id=4", key);
await Post("pause", key);
try { await interrupted.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("pause not detected"); }
catch (InvalidOperationException) { Expect(phone.Reconnecting && !phone.Status.Ended, "pause interrupts playback"); }
await Post("poll?peak=0", key, 409);
await Post(join, token, 403);
await Post(resume, token, 403);
clock.Advance(89);
using var restored = JsonDocument.Parse(await Post("resume?rate=44100&processing=2", key));
Expect(restored.RootElement.GetProperty("key").GetString() == key &&
    phone.Status is { Connected: true, SampleRate: 44100, Processing: 2 } && !phone.Reconnecting,
    "resume within grace keeps key and updates audio settings");
await Post(resume, key);
Expect(phone.SampleRate == 48000 && !phone.LiveActive, "same-key refresh without pause");

for (int heartbeat = 0; heartbeat < 361; heartbeat++)
{
    clock.Advance(5);
    using var response = await Send(client, "poll?peak=0", key);
    response.EnsureSuccessStatusCode();
}
Expect(phone.Status.Connected && !phone.Status.Ended, "heartbeats keep a session alive beyond 30 minutes");

static string Live(int id, int seq, int rate = 48000) => $"live?id={id}&seq={seq}&rate={rate}";
var block = new byte[1536 * sizeof(float)];
BinaryPrimitives.WriteSingleLittleEndian(block, -0.25f);
BinaryPrimitives.WriteSingleLittleEndian(block.AsSpan(^sizeof(float)), 0.75f);
await Post(Live(1, 0), key, 409, block);
var gaps = new List<bool>();
ReadOnlyMemory<float> retained = default;
bool exact = true;
using var subscription = phone.BeginLive((memory, gap) =>
{
    exact &= memory.Length == 1536 && memory.Span[0] == -0.25f && memory.Span[^1] == 0.75f;
    gaps.Add(gap);
    retained = memory;
});
var command = await Poll(key);
int liveId = command.GetProperty("id").GetInt32();
Expect(phone.LiveActive && liveId > 0 && command.GetProperty("state").GetString() == "live" &&
    !string.IsNullOrEmpty(command.GetProperty("title").GetString()), "live command includes positive id and title");
try { using var extra = phone.BeginLive((_, _) => { }); throw new Exception("duplicate live subscription"); }
catch (InvalidOperationException) { Expect(true, "only one live subscription"); }
try { await phone.RecordAsync("互斥", 100, _ => { }, default); throw new Exception("concurrent measurement"); }
catch (InvalidOperationException) { Expect(true, "live prevents measurement"); }
await Post(Live(liveId, 0), token, 403, block);
await Post(Live(liveId, 0), key, 403, block, origin: "null");
await Post(Live(liveId + 1, 0), key, 409, block);
await Post(Live(liveId, -1), key, 400, block);
await Post(Live(liveId, 0, 44100), key, 400, block);
await Post(Live(liveId, 0), key, 400, block, type: "text/plain");
await Post(Live(liveId, 0), key, 400, block[..^1]);
await Post(Live(liveId, 0), key, 400, block[..40]);
await Post(Live(liveId, 0), key, 400, new byte[block.Length * 3]);
foreach (float value in new[] { float.NaN, float.PositiveInfinity, 1.01f, -1.01f })
{
    var invalid = (byte[])block.Clone();
    BinaryPrimitives.WriteSingleLittleEndian(invalid.AsSpan(400), value);
    await Post(Live(liveId, 0), key, 400, invalid);
}
Expect(gaps.Count == 0, "malformed and unauthorized live packets never reach the consumer");
clock.Advance(1);
await Post(Live(liveId, 0), key, 200, block);
Expect(exact && phone.Status.Peak == 0.75f && retained.Length == 1536 && retained.Span.IndexOfAnyExcept(0f) < 0,
    "little-endian mono PCM and callback memory cleared");
await Post(Live(liveId, 0), key, 409, block);
await Post(Live(liveId, 2), key, 200, block);
await Post(Live(liveId, 1), key, 409, block);
await Post(Live(liveId, 3), key, 200, block);
Expect(gaps.SequenceEqual([false, true, false]), "missing block signals exactly one discontinuity");
for (int number = 4; number < 9; number++) await Post(Live(liveId, number), key, 200, block);
await Post(Live(liveId, 9), key, 429, block);
clock.Advance(0.032);
await Post(Live(liveId, 9), key, 200, block);
Expect(gaps.Count == 9 && !gaps[^1], "rate limit recovers without consuming sequence");
subscription.Dispose();
Expect(!phone.LiveActive && (await Poll(key)).GetProperty("state").GetString() == "idle", "dispose restores idle");
await Post(Live(liveId, 10), key, 409, block);

gaps.Clear();
using var restarted = phone.BeginLive((_, gap) => gaps.Add(gap));
int nextId = (await Poll(key)).GetProperty("id").GetInt32();
subscription.Dispose();
await Post(Live(liveId, 11), key, 409, block);
await Post(Live(nextId, 3), key, 200, block);
await Post(Live(nextId, 4), key, 200, block);
Expect(nextId != liveId && gaps.SequenceEqual([true, false]), "first packet lost, seq 3 accepted with gap then continuous");
var firstHalf = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var secondHalf = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var delayed = new SegmentedContent(block, 2, () =>
{
    firstHalf.TrySetResult();
    return secondHalf.Task.WaitAsync(TimeSpan.FromSeconds(2));
});
var inFlight = Send(client, Live(nextId, 5), key, delayed);
await firstHalf.Task.WaitAsync(TimeSpan.FromSeconds(2));
await Post("pause", key);
Expect(!phone.LiveActive && phone.Reconnecting && phone.Status is { Connected: false, Ended: false, Peak: 0 },
    "pause immediately releases live subscription");
await Post(resume, key);
Expect(phone.Status.Connected && !phone.LiveActive && (await Poll(key)).GetProperty("state").GetString() == "idle",
    "immediate resume cannot revive a paused stream");
using var active = phone.BeginLive((_, gap) => gaps.Add(gap));
secondHalf.SetResult();
using var late = await inFlight;
Expect(late.StatusCode == HttpStatusCode.Conflict && gaps.Count == 2, "in-flight PCM cannot cross pause, resume and resubscription");
await Post(Live(nextId, 6), key, 409, block);
restarted.Dispose();
clock.Advance(5.9);
Expect(phone.Status.Connected && phone.LiveActive, "old subscription cannot stop the new one");
clock.Advance(0.2);
Expect(phone.Status is { Connected: false, Ended: false } && phone.Reconnecting && !phone.LiveActive,
    "heartbeat loss after six seconds stops live and allows reconnection");
await Post(join, phone.PairingCode, 403);
await Post("poll?peak=0", token, 403);
clock.Advance(83);
Expect((await Poll(key)).GetProperty("state").GetString() == "idle" && !phone.Reconnecting && phone.Status.Connected,
    "old key recovers with poll before 90 seconds");
var disconnected = phone.RecordAsync("断开", 1000, playback => playback.WaitHandle.WaitOne(9000), default);
try { using var extra = phone.BeginLive((_, _) => { }); throw new Exception("concurrent live"); }
catch (InvalidOperationException) { Expect(true, "measurement prevents live"); }
int recordingId = (await Poll(key)).GetProperty("id").GetInt32();
await Post($"ready?id={recordingId}", key);
await Task.Delay(50);
await Post("leave", key);
try { await disconnected; throw new Exception("disconnect not detected"); }
catch (InvalidOperationException error) { Expect(error.Message.Contains("连接中断") && phone.Status.Ended, "disconnect during playback"); }
Expect(!phone.Reconnecting && !phone.Status.Connected && !phone.LiveActive, "leave ends the session permanently");

await using (var waiting = await PhoneSession.StartAsync(IPAddress.Loopback, clock, default))
{
    clock.Advance(599);
    Expect(!waiting.Status.Ended && !waiting.Reconnecting, "unpaired QR valid at 9:59");
    clock.Advance(1);
    Expect(waiting.Status.Ended, "unpaired QR expires at ten minutes");
}

await using (var manual = await PhoneSession.StartAsync(IPAddress.Loopback, clock, default))
{
    using var peer = CreateClient(manual);
    for (int attempt = 0; attempt < 5; attempt++) await Post(join, "invalid", 403, peer: peer);
    clock.Advance(59);
    await Post(join, manual.PairingCode, 429, peer: peer);
    clock.Advance(1);
    var attempts = await Task.WhenAll(Send(peer, join, manual.PairingCode), Send(peer, join, manual.PairingCode));
    using var first = attempts[0];
    using var second = attempts[1];
    Expect(attempts.Count(reply => reply.StatusCode == HttpStatusCode.OK) == 1 &&
        attempts.Count(reply => reply.StatusCode == HttpStatusCode.Forbidden) == 1, "PIN cooldown ends, only one concurrent join wins");
    using var winner = JsonDocument.Parse(await attempts.Single(reply => reply.IsSuccessStatusCode).Content.ReadAsStringAsync());
    string owner = winner.RootElement.GetProperty("key").GetString()!;
    await Post("pause", owner, peer: peer);
    clock.Advance(89);
    await Post("pause", owner, peer: peer);
    clock.Advance(1);
    Expect(manual.Status.Ended && !manual.Reconnecting, "repeated pause cannot extend the 90-second grace period");
}

await using (var silent = await PhoneSession.StartAsync(IPAddress.Loopback, clock, default))
{
    using var peer = CreateClient(silent);
    await Post(join, silent.PairingCode, peer: peer);
    clock.Advance(89);
    await Post("poll?peak=0", silent.PairingCode, 403, peer: peer);
    clock.Advance(1);
    Expect(silent.Status.Ended && !silent.Reconnecting, "unauthorized traffic cannot renew the disconnected session");
}

await using (var slow = await PhoneSession.StartAsync(IPAddress.Loopback))
{
    using var peer = CreateClient(slow);
    using var paired = JsonDocument.Parse(await Post(join, slow.PairingCode, peer: peer));
    string owner = paired.RootElement.GetProperty("key").GetString()!;
    var recording = slow.RecordAsync("慢速上传", 100, _ => { }, default);
    await Post("ready?id=1", owner, peer: peer);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    while (true)
    {
        using var state = JsonDocument.Parse(await Post("poll?peak=0", owner, peer: peer));
        if (state.RootElement.GetProperty("state").GetString() == "finish") break;
        await Task.Delay(20, deadline.Token);
    }
    const int frames = 48000 * 16;
    var payload = new byte[frames * sizeof(float)];
    BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(^sizeof(float)), 0.125f);
    using var upload = new SegmentedContent(payload, 8, () => Task.Delay(1000));
    string url = $"audio?id=1&rate=48000&frames={frames}";
    using var result = await Send(peer, url, owner, upload);
    var samples = await recording;
    Expect(result.IsSuccessStatusCode && slow.Status.Connected && samples.Length == frames && samples[^1] == 0.125f,
        "7-second 3 MB upload without polling keeps the connection alive");
    Array.Clear(samples);
    await Post(url, owner, 409, peer: peer);
}
Console.WriteLine($"Phone protocol checks passed {checks}");

sealed class ManualClock : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public void Advance(double seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
}

sealed class SegmentedContent : HttpContent
{
    private readonly byte[] bytes;
    private readonly int parts;
    private readonly Func<Task> between;

    public SegmentedContent(byte[] bytes, int parts, Func<Task> between)
    {
        this.bytes = bytes;
        this.parts = parts;
        this.between = between;
        Headers.ContentType = new("application/octet-stream");
    }

    protected override bool TryComputeLength(out long length)
    {
        length = bytes.Length;
        return true;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        for (int part = 0; part < parts; part++)
        {
            if (part > 0) await between();
            int offset = bytes.Length * part / parts;
            int end = bytes.Length * (part + 1) / parts;
            await stream.WriteAsync(bytes.AsMemory(offset, end - offset));
            await stream.FlushAsync();
        }
    }
}
