using AudioDsp.Audio;
using Microsoft.AspNetCore.Http;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AudioDsp.Phone;

public sealed partial class PhoneSession : ILiveMicrophone
{
    private sealed class LiveSubscription(PhoneSession owner, int id, Action<ReadOnlyMemory<float>, bool> receive) : IDisposable
    {
        internal readonly int Id = id;
        internal readonly object Delivery = new();
        internal Action<ReadOnlyMemory<float>, bool>? Receive = receive;
        internal int LastSequence = -1;
        private long refill = owner.clock.GetTimestamp();
        private double framesAvailable = owner.SampleRate * 0.256;

        internal void Reserve(int frames)
        {
            long now = owner.clock.GetTimestamp();
            double elapsed = owner.clock.GetElapsedTime(refill, now).TotalSeconds;
            refill = now;
            framesAvailable = Math.Min(owner.SampleRate * 0.256, framesAvailable + elapsed * owner.SampleRate * 1.1);
            if (framesAvailable < frames)
                throw new BadHttpRequestException("实时音频发送过快。", 429);
            framesAvailable -= frames;
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (owner.live == this) owner.live = null;
                Receive = null;
            }
        }
    }

    private LiveSubscription? live;

    public bool LiveActive
    {
        get { lock (gate) return RefreshConnection() == Connection.Connected && live != null; }
    }

    public IDisposable BeginLive(Action<ReadOnlyMemory<float>, bool> receive)
    {
        ArgumentNullException.ThrowIfNull(receive);
        lock (gate)
        {
            EnsureAvailable();
            return live = new LiveSubscription(this, ++sequence, receive);
        }
    }

    private static void CheckSequence(LiveSubscription current, int number)
    {
        if (number < 0) throw new BadHttpRequestException("实时音频序号无效。");
        if (number <= current.LastSequence)
            throw new BadHttpRequestException("实时音频序号不匹配。", 409);
    }

    private async Task<object> ReadLiveAsync(HttpRequest request, CancellationToken aborted)
    {
        LiveSubscription current;
        int number, frames;
        lock (gate)
        {
            Authenticate(request);
            if (live == null || live.Id != Integer(request, "id"))
                throw new BadHttpRequestException("实时传输未开启或已停止。", 409);
            current = live;
            number = Integer(request, "seq");
            CheckSequence(current, number);
            if (Integer(request, "rate") != SampleRate ||
                !string.Equals(request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
                request.ContentLength is not long length || length % sizeof(float) != 0 ||
                length < SampleRate * 0.016 * sizeof(float) || length > SampleRate * 0.064 * sizeof(float))
                throw new BadHttpRequestException("实时音频长度或格式无效。");
            frames = (int)length / sizeof(float);
            current.Reserve(frames);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted, ended.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var bytes = new byte[frames * sizeof(float)];
        var samples = new float[frames];
        try
        {
            await request.Body.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
            float maximum = 0;
            for (int index = 0; index < frames; index++)
            {
                float value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(index * sizeof(float)));
                if (!float.IsFinite(value) || Math.Abs(value) > 1)
                    throw new BadHttpRequestException("实时音频采样值无效。");
                samples[index] = value;
                maximum = Math.Max(maximum, Math.Abs(value));
            }
            lock (current.Delivery)
            {
                bool gap;
                Action<ReadOnlyMemory<float>, bool> receive;
                lock (gate)
                {
                    if (RefreshConnection() != Connection.Connected || current != live || current.Receive == null)
                        throw new BadHttpRequestException("实时传输已停止。", 409);
                    CheckSequence(current, number);
                    receive = current.Receive;
                    gap = number != current.LastSequence + 1;
                    current.LastSequence = number;
                    lastContact = clock.GetTimestamp();
                    peak = maximum;
                }
                try { receive(samples, gap); }
                catch
                {
                    current.Dispose();
                    throw;
                }
            }
            return new { };
        }
        finally
        {
            Array.Clear(samples);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
