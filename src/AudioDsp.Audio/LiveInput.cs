using AudioDsp.Core;

namespace AudioDsp.Audio;

internal sealed class LiveInput : IDisposable
{
    private readonly MonoConverter converter;
    private readonly DriftBuffer buffer;
    private readonly float[] stereo;
    private IDisposable? subscription;
    private int discontinuity;
    private long lastPacket;
    internal int Rate => converter.Rate;
    internal double BufferedMs => buffer.BufferedMs;
    internal bool Stalled => Environment.TickCount64 - Interlocked.Read(ref lastPacket) > 3000;

    internal LiveInput(ILiveMicrophone microphone)
    {
        converter = new MonoConverter(microphone.SampleRate);
        buffer = new DriftBuffer(Rate, Rate, 72, 0);
        stereo = new float[Rate / 2];
        lastPacket = Environment.TickCount64;
        subscription = microphone.BeginLive(Receive);
    }

    private void Receive(ReadOnlyMemory<float> data, bool gap)
    {
        lock (converter)
        {
            if (buffer.BufferedMs > 180)
            {
                buffer.DiscardQueued();
                gap = true;
            }
            int length = converter.Convert(data.Span, stereo, gap);
            if (gap) Interlocked.Exchange(ref discontinuity, 1);
            buffer.Write(stereo.AsSpan(0, length));
            Interlocked.Exchange(ref lastPacket, Environment.TickCount64);
        }
    }

    internal bool Read(Span<float> destination)
    {
        buffer.Read(destination);
        return Interlocked.Exchange(ref discontinuity, 0) != 0;
    }

    public void Dispose() => Interlocked.Exchange(ref subscription, null)?.Dispose();
}
