using System.Numerics;

namespace AudioDsp.Audio;

internal static class RemoteAlignment
{
    internal static void ValidateRecording(float[] recording, int sampleRate, int durationMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(recording);
        if (sampleRate is < 16000 or > 192000 || recording.Length < sampleRate * durationMs / 1000 ||
            recording.Length > sampleRate * 16)
            throw new InvalidOperationException("手机录音长度或采样率无效，请重新测量。");
        float peak = 0;
        for (int frame = 0; frame < recording.Length; frame++)
        {
            if ((frame & 16383) == 0) token.ThrowIfCancellationRequested();
            float level = Math.Abs(recording[frame]);
            if (!float.IsFinite(level) || level >= 0.99f)
                throw new InvalidOperationException("手机麦克风过载或录音异常，请降低测试音量。");
            peak = Math.Max(peak, level);
        }
        if (peak < 0.000005f)
            throw new InvalidOperationException("手机录音接近静音，请检查麦克风权限和播放音量。");
    }

    internal static CalibrationClock ReferenceClock(float[] recording, int sampleRate, float[] sweep,
        float[]? quadrature, double firstMs, double lastMs, CancellationToken token)
    {
        int stride = Stride(sampleRate, quadrature == null ? 12000 : 1000);
        var scores = Correlations(recording, sweep, quadrature, stride, token);
        double framesPerMs = sampleRate / (1000d * stride);
        int gap = (int)Math.Round((lastMs - firstMs) * framesPerMs);
        int radius = (int)Math.Ceiling(gap * 0.003);
        if (gap <= radius || gap - radius >= scores.Length)
            throw new InvalidOperationException("播放时间戳与手机录音长度不符。");

        int LastPeak(int first)
        {
            int best = first + gap - radius;
            int end = Math.Min(scores.Length - 1, first + gap + radius);
            for (int index = best + 1; index <= end; index++)
                if (scores[index] > scores[best]) best = index;
            return best;
        }

        var pairs = new double[scores.Length - gap + radius];
        for (int first = 0; first < pairs.Length; first++)
        {
            if ((first & 4095) == 0) token.ThrowIfCancellationRequested();
            if (scores[first] >= 0.12)
                pairs[first] = scores[first] * scores[LastPeak(first)];
        }
        int start = UniquePeak(pairs, 0.12 * 0.12, framesPerMs);
        double firstFrame = Interpolate(scores, start);
        double lastFrame = Interpolate(scores, LastPeak(start));
        double rate = (lastMs - firstMs) * framesPerMs / (lastFrame - firstFrame);
        if (!double.IsFinite(rate) || Math.Abs(rate - 1) > 0.0025)
            throw new InvalidOperationException("手机采样时钟偏差过大或录音有丢帧，请重试。");
        return new CalibrationClock(firstMs - firstFrame * rate / framesPerMs, rate, 0);
    }

    internal static float[] CropSweep(float[] recording, int sampleRate, float[] template,
        CancellationToken cancellationToken)
    {
        ValidateRecording(recording, sampleRate, SweepSignal.DurationMs, cancellationToken);
        ArgumentNullException.ThrowIfNull(template);
        if (template.Length != sampleRate * SweepSignal.DurationMs / 1000)
            throw new InvalidOperationException("扫频模板与手机录音采样率不符。");

        int margin = sampleRate / 2;
        var active = template.AsSpan(margin, template.Length - 2 * margin);
        int stride = Stride(sampleRate, 12000);
        var scores = Correlations(recording, active, default, stride, cancellationToken);
        int coarse = UniquePeak(scores, 0.15, sampleRate / (1000d * stride)) * stride;
        int best = coarse;
        double maximum = 0;
        int end = Math.Min(recording.Length - active.Length, coarse + 2 * stride);
        for (int start = Math.Max(0, coarse - 2 * stride); start <= end; start++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double dot = 0;
            for (int index = 0; index < active.Length; index++)
                dot += (double)recording[start + index] * active[index];
            if (Math.Abs(dot) > maximum)
            {
                maximum = Math.Abs(dot);
                best = start;
            }
        }

        int offset = best - margin;
        if (offset < 0 || offset + template.Length > recording.Length)
            throw new InvalidOperationException("手机录音未覆盖完整扫频，请保持连接并重新测量。");
        var aligned = recording.AsSpan(offset, template.Length);
        CheckCoverage(aligned, active, margin);
        cancellationToken.ThrowIfCancellationRequested();
        return aligned.ToArray();
    }

    private static void CheckCoverage(ReadOnlySpan<float> aligned, ReadOnlySpan<float> template, int margin)
    {
        static double Variance(ReadOnlySpan<float> samples)
        {
            double sum = 0, squares = 0;
            foreach (double value in samples)
            {
                sum += value;
                squares += value * value;
            }
            double mean = sum / samples.Length;
            return Math.Max(0, squares / samples.Length - mean * mean);
        }

        double noise = Math.Max(1e-12, Variance(aligned[(margin / 5)..margin]));
        double total = 0, covered = 0;
        const int sections = 8;
        for (int section = 0; section < sections; section++)
        {
            int start = section * template.Length / sections;
            int count = (section + 1) * template.Length / sections - start;
            double weight = Variance(template.Slice(start, count));
            total += weight;
            if (Variance(aligned.Slice(margin + start, count)) > 2 * noise)
                covered += weight;
        }
        if (!(covered > 0.5 * total))
            throw new InvalidOperationException("手机录音中有效扫频时段不足，请关闭降噪并保持安静。");
    }

    private static int Stride(int sampleRate, int targetRate) => (sampleRate + targetRate - 1) / targetRate;

    private static double Interpolate(double[] scores, int peak)
    {
        if (peak == 0 || peak == scores.Length - 1) return peak;
        double left = scores[peak - 1], right = scores[peak + 1];
        double curvature = 2 * scores[peak] - left - right;
        return curvature > 0 ? peak + Math.Clamp((right - left) / (2 * curvature), -0.5, 0.5) : peak;
    }

    private static int UniquePeak(double[] scores, double minimum, double framesPerMs)
    {
        int best = 0;
        for (int index = 1; index < scores.Length; index++)
            if (scores[index] > scores[best]) best = index;
        if (!(scores[best] >= minimum))
            throw new InvalidOperationException("手机录音中未找到清晰的扫频，请检查音量并关闭降噪和回声消除。");
        for (int index = 0; index < scores.Length; index++)
            if (Math.Abs(index - best) > 40 * framesPerMs && scores[index] > 0.8 * scores[best])
                throw new InvalidOperationException("手机录音中有多个相近强峰，无法确定扫频起点，请保持安静并重测。");
        return best;
    }

    private static double Average(ReadOnlySpan<float> samples, int start, int stride)
    {
        double sum = 0;
        for (int index = start; index < start + stride; index++) sum += samples[index];
        return sum / stride;
    }

    private static double[] Correlations(float[] recording, ReadOnlySpan<float> template,
        ReadOnlySpan<float> quadrature, int stride, CancellationToken token)
    {
        int frames = recording.Length / stride;
        int count = template.Length / stride;
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)frames);
        var signal = new Complex[size];
        var filter = new Complex[size];
        var energy = new double[frames + 1];
        try
        {
            double mean = Average(recording, 0, recording.Length);
            for (int frame = 0; frame < frames; frame++)
            {
                if ((frame & 4095) == 0) token.ThrowIfCancellationRequested();
                double value = Average(recording, frame * stride, stride) - mean;
                signal[frame] = value;
                energy[frame + 1] = energy[frame] + value * value;
            }
            double power = 0;
            for (int index = 0; index < count; index++)
            {
                double real = Average(template, index * stride, stride);
                double imaginary = quadrature.IsEmpty ? 0 : Average(quadrature, index * stride, stride);
                filter[index] = new Complex(real, imaginary);
                power += real * real;
            }
            if (!(power > 0) || !double.IsFinite(power))
                throw new InvalidOperationException("扫频模板无效或接近静音。");

            Fourier.Transform(signal, false, token);
            Fourier.Transform(filter, false, token);
            for (int bin = 0; bin < size; bin++)
                signal[bin] *= Complex.Conjugate(filter[bin]);
            Fourier.Transform(signal, true, token);

            var scores = new double[frames - count + 1];
            for (int offset = 0; offset < scores.Length; offset++)
            {
                double local = energy[offset + count] - energy[offset];
                if (local > count * 1e-12)
                    scores[offset] = signal[offset].Magnitude / size / Math.Sqrt(local * power);
            }
            return scores;
        }
        finally
        {
            Array.Clear(signal);
            Array.Clear(energy);
        }
    }
}
