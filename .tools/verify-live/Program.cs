using AudioDsp.Audio;
using AudioDsp.Core;
using AudioDsp.Phone;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

int checks = 0;
void Check(bool ok, string title)
{
    if (!ok) throw new Exception(title);
    checks++;
}

var random = new Random(751);
foreach (int rate in new[] { 16000, 22050, 32000, 44100, 48000, 88200, 96000 })
{
    var fake = new SimulatedPhone(rate);
    using var live = new LiveInput(fake);
    var block = new float[2 * live.Rate / 100];
    Check(live.Rate == EngineSettings.StreamRate(rate), "internal rate");
    Check(!live.Read(block) && block.All(sample => sample == 0), "silence before data");
    int packet = 0;
    int received = 0;
    int peakChanges = 0;
    double energy = 0;
    float previous = 0;
    bool finite = true, stereo = true;
    int nextPacketMs = 0;
    for (int elapsed = 0; elapsed < 3000; elapsed += 10)
    {
        while (elapsed >= nextPacketMs)
        {
            int frames = (int)Math.Round(rate * (++packet * 0.032)) - received;
            var signal = new float[frames];
            for (int frame = 0; frame < frames; frame++)
                signal[frame] = (float)(0.2 * Math.Sin(Math.Tau * 500 * (frame + received) / rate));
            fake.Send(signal);
            Array.Clear(signal);
            received += frames;
            nextPacketMs = packet * 32 + random.Next(-6, 7);
        }
        live.Read(block);
        if (elapsed < 500) continue;
        for (int index = 0; index < block.Length; index += 2)
        {
            float current = block[index];
            finite &= float.IsFinite(current);
            stereo &= current == block[index + 1];
            if (current >= 0 && previous < 0) peakChanges++;
            previous = current;
            energy += current * current;
        }
    }
    Check(finite && stereo, "mono mapped to both channels");
    Check(peakChanges is >= 1248 and <= 1252, $"preserved pitch at {rate}, {peakChanges}");
    Check(Math.Abs(energy / (2.5 * live.Rate) - 0.02) < 0.001, "stable signal energy");
    Check(live.BufferedMs is > 10 and < 150, "bounded jitter");
    fake.Send(new float[rate / 32], true);
    Check(live.Read(block) && !live.Read(block), "single gap marker");
    for (int index = 0; index < 60; index++) live.Read(block);
    Check(block.All(sample => sample == 0), "underrun fades to silence");
    for (int index = 0; index < 100; index++) fake.Send(new float[rate / 32]);
    Check(live.BufferedMs < 230 && live.Read(block), "bounded stalled consumer");
    live.Dispose();
    Check(!fake.Listening, "subscription released");
    var profile = await InputNoiseCapture.LearnPhoneAsync(fake, null, default);
    Check(profile.InputId == Routing.PhoneId && profile.SampleRate == live.Rate && !profile.Loopback,
        "mobile noise matches converted signal");
    Check(fake.LastRecording!.All(sample => sample == 0), "noise capture cleared");
    Console.WriteLine($"PASS {rate} Hz, 500 Hz tone / jitter / underrun / overload / noise");
}

var phoneSetup = new EngineSettings
{
    InputId = Routing.PhoneId,
    InputName = "手机麦克风",
    Outputs = [new OutputSettings { DeviceId = "mock-output" }]
};
Routing.Validate(phoneSetup, true);
Check(Routing.VolumeSources(phoneSetup, [new DeviceInfo(Routing.PhoneId, "手机麦克风", true, 48000, 1, false)]).Length == 0,
    "no Windows endpoint for phone");
foreach (var invalid in new[] { phoneSetup with { Loopback = true }, phoneSetup with { VolumeMode = VolumeMode.Follow, VolumeSourceId = "fake" } })
{
    try { Routing.Validate(invalid); throw new Exception("invalid phone routing"); }
    catch (InvalidDataException) { checks++; }
}
using (var engine = new AudioEngine())
{
    try { engine.Start(phoneSetup); throw new Exception("missing phone accepted"); }
    catch (InvalidOperationException) { Check(!engine.Snapshot().Running, "no fallback when offline"); }
}

await using var session = await PhoneSession.StartAsync(IPAddress.Loopback);
using var http = new HttpClient(new HttpClientHandler
{
    UseProxy = false,
    ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
        certificate?.GetCertHashString(HashAlgorithmName.SHA256) == session.Fingerprint
}) { BaseAddress = new Uri(session.Address), Timeout = TimeSpan.FromSeconds(5) };
string key = new Uri(session.PairingLink).Fragment[1..];
async Task<JsonElement> Post(string path, byte[]? body = null, string? attempt = null)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, path);
    request.Headers.Add("Origin", session.Address.TrimEnd('/'));
    request.Headers.Add("X-Pair", key);
    if (attempt != null) request.Headers.Add("X-Join-Id", attempt);
    if (body != null)
    {
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new("application/octet-stream");
    }
    using var reply = await http.SendAsync(request);
    reply.EnsureSuccessStatusCode();
    using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
    return json.RootElement.Clone();
}
string attempt = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
const string join = "join?rate=48000&processing=0";
string firstKey = (await Post(join, attempt: attempt)).GetProperty("key").GetString()!;
try { await Post(join, attempt: new string('0', 64)); throw new Exception("second tab claimed pairing"); }
catch (HttpRequestException error) { Check(error.StatusCode == HttpStatusCode.Forbidden, "different join attempt rejected"); }
string retryKey = (await Post(join, attempt: attempt)).GetProperty("key").GetString()!;
Check(firstKey == retryKey && retryKey != key, "lost first response recovered");
string initialToken = key;
key = retryKey;
await Post("poll?peak=0");
key = initialToken;
try { await Post(join, attempt: attempt); throw new Exception("acknowledged join replayed"); }
catch (HttpRequestException error) { Check(error.StatusCode == HttpStatusCode.Forbidden, "join closed after first poll"); }
key = retryKey;
using (var worker = new CaptureWorker(Routing.PhoneId, false, session))
{
    worker.Start();
    var poll = await Post("poll?peak=0.25");
    Check(poll.GetProperty("state").GetString() == "live" && session.LiveActive, "engine requested live");
    int id = poll.GetProperty("id").GetInt32();
    var mono = Enumerable.Range(0, 1536).Select(frame => (float)(0.25 * Math.Sin(Math.Tau * 500 * frame / 48000))).ToArray();
    var bytes = new byte[mono.Length * sizeof(float)];
    Buffer.BlockCopy(mono, 0, bytes, 0, bytes.Length);
    for (int index = 0; index < 16; index++)
    {
        int sequence = index >= 8 ? index + 1 : index;
        await Post($"live?id={id}&seq={sequence}&rate=48000", bytes);
        await Task.Delay(31);
    }
    Check(worker.Source is { Id: Routing.PhoneId, SampleRate: 48000 } && worker.Error == null, "internal source only");
    Check(worker.TakePeak() is > 0.24f and < 0.27f && worker.Discontinuities >= 1, "HTTPS live PCM in engine, dropped packet detected");
    await Task.Delay(380);
    worker.TakePeak();
    await Task.Delay(60);
    Check(worker.TakePeak() == 0, "network interruption returns silence");
}
Check(!session.LiveActive && session.Status.Connected && (await Post("poll?peak=0")).GetProperty("state").GetString() == "idle",
    "engine stops, connection remains");
await Post("leave");
Check(session.Status.Ended, "manual release");
Console.WriteLine($"Live checks passed {checks}");

sealed class SimulatedPhone(int rate) : ILiveMicrophone, IRemoteMicrophone, IDisposable
{
    private Action<ReadOnlyMemory<float>, bool>? receiver;
    public int SampleRate => rate;
    public bool Listening => receiver != null;
    public float[]? LastRecording { get; private set; }

    public IDisposable BeginLive(Action<ReadOnlyMemory<float>, bool> receive)
    {
        receiver = receive;
        return this;
    }

    public void Send(float[] samples, bool gap = false) => receiver!(samples, gap);

    public Task<float[]> RecordAsync(string title, int durationMs, Action<CancellationToken> play, CancellationToken token)
    {
        var random = new Random(395);
        LastRecording = Enumerable.Range(0, rate * durationMs / 1000).Select(_ => (float)((random.NextDouble() - 0.5) * 0.001)).ToArray();
        return Task.FromResult(LastRecording);
    }

    public void Dispose() => receiver = null;
}
