using System;
using System.Numerics;
using System.Threading;

namespace AudioDsp.Core;

public sealed class DriftBuffer
{
    private readonly int inputRate;
    private readonly int outputRate;
    private readonly int targetFrames;
    private readonly double nominalStep;
    private readonly int fadeFrames;
    private readonly SincResampler resampler;
    private readonly ClockRecovery clock;

    private long writtenFrame;
    private long discardThrough;
    private long overruns;
    private double captureEpochMs = double.NaN;
    private double alignmentErrorMs = double.NaN;
    private readonly double targetLatencyMs;

    private long readFrame;
    private long underruns;
    private double fraction;
    private bool playing;
    private int fadeInPosition;
    private int fadeOutRemaining;
    private Vector2 lastSample;

    public DriftBuffer(int inputRate = 48000, int outputRate = 48000, int targetMs = 50, double endpointBufferMs = 20)
    {
        if (inputRate is not (44100 or 48000 or 96000))
            throw new ArgumentOutOfRangeException(nameof(inputRate));
        if (outputRate is not (44100 or 48000 or 96000))
            throw new ArgumentOutOfRangeException(nameof(outputRate));
        if (targetMs is < 20 or > 200)
            throw new ArgumentOutOfRangeException(nameof(targetMs));

        this.inputRate = inputRate;
        this.outputRate = outputRate;
        targetFrames = (inputRate * targetMs + 999) / 1000;
        targetLatencyMs = targetMs + endpointBufferMs;
        nominalStep = (double)inputRate / outputRate;
        fadeFrames = outputRate * 4 / 1000;
        resampler = new SincResampler(inputRate, outputRate);
        clock = new ClockRecovery(targetMs);
    }

    public double BufferedMs
    {
        get
        {
            long queued = Volatile.Read(ref writtenFrame) - Volatile.Read(ref readFrame);
            return Math.Max(0, queued) * 1000.0 / inputRate;
        }
    }

    public double DriftPpm => clock.DriftPpm;
    public long Underruns => Volatile.Read(ref underruns);
    public long Overruns => Volatile.Read(ref overruns);
    public double AlignmentErrorMs => Volatile.Read(ref alignmentErrorMs);

    public void DiscardQueued() => Volatile.Write(ref discardThrough, Volatile.Read(ref writtenFrame));

    public void Write(ReadOnlySpan<float> stereo, double firstFrameMs = double.NaN)
    {
        if ((stereo.Length & 1) != 0)
            throw new ArgumentException("Interleaved stereo requires complete frames.", nameof(stereo));
        if (stereo.IsEmpty)
            return;

        long released = Volatile.Read(ref readFrame);
        if (released < discardThrough)
            return;

        long queued = writtenFrame - released;
        if (stereo.Length / 2 > resampler.Capacity - queued)
        {
            Volatile.Write(ref overruns, overruns + 1);
            if (queued > 0)
            {
                Volatile.Write(ref discardThrough, writtenFrame);
                return;
            }

            stereo = stereo[^(targetFrames * 2)..];
        }

        resampler.Write(writtenFrame, stereo);
        Volatile.Write(ref captureEpochMs, firstFrameMs - writtenFrame * 1000.0 / inputRate);
        Volatile.Write(ref writtenFrame, writtenFrame + stereo.Length / 2);
    }

    public void Read(Span<float> stereo, double playbackTimeMs = double.NaN)
    {
        if ((stereo.Length & 1) != 0)
            throw new ArgumentException("Interleaved stereo requires complete frames.", nameof(stereo));
        if (stereo.IsEmpty)
            return;

        long discard = Volatile.Read(ref discardThrough);
        if (readFrame < discard)
            Stop(discard);

        if (fadeOutRemaining > 0)
        {
            int original = stereo.Length;
            stereo = FadeOut(stereo);
            playbackTimeMs += (original - stereo.Length) * 500.0 / outputRate;
        }
        if (stereo.IsEmpty)
            return;

        long written = Volatile.Read(ref writtenFrame);
        long frame = readFrame;
        double queued = written - frame - fraction;
        double duration = (double)(stereo.Length / 2) / outputRate;
        double step = nominalStep * (1 + clock.CorrectionPpm * 1e-6);
        double timeErrorMs = playbackTimeMs - Volatile.Read(ref captureEpochMs)
            - (frame + fraction) * 1000.0 / inputRate - targetLatencyMs;
        if (Math.Abs(timeErrorMs) > (playing ? 25 : 45)) timeErrorMs = double.NaN;
        if (!playing)
        {
            if (queued < targetFrames)
            {
                stereo.Clear();
                return;
            }

            double reserve = clock.ReserveMs(duration * 1000) * inputRate / 1000;
            int playable = Math.Max(1, (int)Math.Ceiling((queued - reserve) / step));
            int prefix = Math.Max(0, stereo.Length / 2 - playable);
            if (double.IsFinite(timeErrorMs))
            {
                prefix = Math.Max(0, (int)Math.Ceiling(-timeErrorMs * outputRate / 1000));
                if (prefix >= stereo.Length / 2)
                {
                    stereo.Clear();
                    return;
                }
                double advanceFrames = Math.Max(0, timeErrorMs * inputRate / 1000 + prefix * step);
                if (advanceFrames + (stereo.Length / 2 - prefix) * step + resampler.LookAhead < queued)
                {
                    frame += (int)advanceFrames;
                    fraction = advanceFrames - (int)advanceFrames;
                }
            }
            stereo[..(2 * prefix)].Clear();
            stereo = stereo[(2 * prefix)..];
            playing = true;
        }
        else
        {
            clock.Update(queued * 1000 / inputRate, duration, timeErrorMs);
            Volatile.Write(ref alignmentErrorMs, timeErrorMs);
        }

        double finalStep = nominalStep * (1 + clock.CorrectionPpm * 1e-6);
        double increment = (finalStep - step) / (stereo.Length / 2);
        for (int index = 0; index < stereo.Length; index += 2)
        {
            if (frame >= written - resampler.LookAhead)
            {
                written = Volatile.Read(ref writtenFrame);
                if (frame >= written - resampler.LookAhead)
                {
                    Volatile.Write(ref underruns, underruns + 1);
                    Stop(written);
                    FadeRenderedTail(stereo[..index]);
                    FadeOut(stereo[index..]).Clear();
                    return;
                }
            }

            Vector2 sample = resampler.Sample(frame, fraction);
            if (fadeInPosition < fadeFrames)
                sample *= Envelope(++fadeInPosition);
            stereo[index] = sample.X;
            stereo[index + 1] = sample.Y;
            lastSample = sample;

            fraction += step;
            int advance = (int)fraction;
            fraction -= advance;
            frame += advance;
            step += increment;
        }

        Volatile.Write(ref readFrame, frame);
    }

    private void Stop(long resumeFrame)
    {
        if (playing)
            fadeOutRemaining = fadeFrames;
        playing = false;
        fadeInPosition = 0;
        fraction = 0;
        clock.Reset();
        Volatile.Write(ref alignmentErrorMs, double.NaN);
        resampler.ClearHistory(resumeFrame);
        Volatile.Write(ref readFrame, resumeFrame);
    }

    private void FadeRenderedTail(Span<float> stereo)
    {
        int start = Math.Max(0, stereo.Length - 2 * fadeOutRemaining);
        for (int index = start; index < stereo.Length; index += 2)
        {
            float gain = Envelope(--fadeOutRemaining);
            stereo[index] *= gain;
            stereo[index + 1] *= gain;
        }
    }

    private Span<float> FadeOut(Span<float> stereo)
    {
        int count = Math.Min(fadeOutRemaining, stereo.Length / 2);
        for (int index = 0; index < count; index++)
        {
            Vector2 sample = lastSample * Envelope(--fadeOutRemaining);
            stereo[2 * index] = sample.X;
            stereo[2 * index + 1] = sample.Y;
        }

        return stereo[(count * 2)..];
    }

    private float Envelope(int position)
    {
        float progress = (float)position / fadeFrames;
        return progress * progress * (3 - 2 * progress);
    }
}
