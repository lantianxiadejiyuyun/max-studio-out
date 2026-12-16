using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AudioDsp.Core;

internal sealed class SincResampler
{
    private const int Phases = 512;
    private readonly int taps;
    private readonly int mask;
    private readonly float[] left;
    private readonly float[] right;
    private readonly float[] coefficients;

    public int LookAhead => taps / 2;
    public int Capacity => mask + 1 - (LookAhead - 1);

    public SincResampler(int inputRate, int outputRate)
    {
        double bandwidth = Math.Min(1.0, (double)outputRate / inputRate);
        bool narrowTransition = Math.Min(inputRate, outputRate) == 44100;
        int width = Vector<float>.Count;
        taps = (int)Math.Ceiling((narrowTransition ? 192 : 128) / (bandwidth * width)) * width;
        coefficients = CreateKernel(bandwidth * (narrowTransition ? 0.95 : 0.93));

        int length = (int)BitOperations.RoundUpToPowerOf2((uint)(inputRate / 2 + taps));
        mask = length - 1;
        left = new float[length + taps - 1];
        right = new float[length + taps - 1];
    }

    private float[] CreateKernel(double cutoff)
    {
        var table = new float[(Phases + 1) * taps];
        for (int phase = 0; phase <= Phases; phase++)
        {
            int offset = phase * taps;
            double sum = 0;
            for (int tap = 0; tap < taps; tap++)
            {
                double distance = tap - (LookAhead - 1) - (double)phase / Phases;
                double angle = Math.PI * distance / LookAhead;
                double window = 0.35875 + 0.48829 * Math.Cos(angle)
                    + 0.14128 * Math.Cos(2 * angle) + 0.01168 * Math.Cos(3 * angle);
                double sinc = distance == 0 ? cutoff : Math.Sin(Math.PI * cutoff * distance) / (Math.PI * distance);
                double weight = window * sinc;
                table[offset + tap] = (float)weight;
                sum += weight;
            }

            for (int tap = 0; tap < taps; tap++)
                table[offset + tap] = (float)(table[offset + tap] / sum);
        }

        return table;
    }

    public void Write(long firstFrame, ReadOnlySpan<float> stereo)
    {
        int start = (int)(firstFrame & mask);
        while (!stereo.IsEmpty)
        {
            int count = Math.Min(stereo.Length / 2, mask + 1 - start);
            for (int index = 0; index < count; index++)
            {
                left[start + index] = stereo[2 * index];
                right[start + index] = stereo[2 * index + 1];
            }

            int mirrored = Math.Min(count, taps - 1 - start);
            if (mirrored > 0)
            {
                left.AsSpan(start, mirrored).CopyTo(left.AsSpan(mask + 1 + start));
                right.AsSpan(start, mirrored).CopyTo(right.AsSpan(mask + 1 + start));
            }

            stereo = stereo[(2 * count)..];
            start = 0;
        }
    }

    public void ClearHistory(long frame)
    {
        for (int distance = 1; distance < LookAhead; distance++)
        {
            int index = (int)((frame - distance) & mask);
            left[index] = right[index] = 0;
            if (index < taps - 1)
                left[mask + 1 + index] = right[mask + 1 + index] = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 Sample(long frame, double fraction)
    {
        int start = (int)((frame - (LookAhead - 1)) & mask);
        double position = fraction * Phases;
        int phase = (int)position;
        int offset = phase * taps;
        var mix = new Vector<float>((float)(position - phase));
        var leftSum = Vector<float>.Zero;
        var rightSum = Vector<float>.Zero;
        for (int tap = 0; tap < taps; tap += Vector<float>.Count)
        {
            var current = new Vector<float>(coefficients, offset + tap);
            var next = new Vector<float>(coefficients, offset + taps + tap);
            var weight = current + (next - current) * mix;
            leftSum += new Vector<float>(left, start + tap) * weight;
            rightSum += new Vector<float>(right, start + tap) * weight;
        }

        return new Vector2(Vector.Sum(leftSum), Vector.Sum(rightSum));
    }
}
