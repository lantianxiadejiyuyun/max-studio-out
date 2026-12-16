using System.Numerics;

namespace AudioDsp.Audio;

internal sealed class CalibrationSignal(bool bassMode, int? levelDb = null)
{
    private readonly double amplitude = Amplitude(bassMode, levelDb ?? DelayCalibration.DefaultLevelDb(bassMode));
    internal int DurationMs => bassMode ? 8500 : 3900;
    internal int PreviewMs => bassMode ? 1150 : 446;
    internal const int Repeats = 3;
    private const int WarmupMs = 650;
    private int SpacingMs => bassMode ? 1300 : 520;
    private readonly record struct Peak(double Frame, double Quality, int Bands = 0);

    internal int FrameAt(int sampleRate, int slot) =>
        (int)Math.Round((WarmupMs + slot * SpacingMs) * sampleRate / 1000.0);

    private bool Descending(bool other, int repeat) => other ^ (bassMode && repeat == 1);

    private static double Amplitude(bool bass, int level)
    {
        if (level < DelayCalibration.MinimumLevelDb || level > DelayCalibration.MaximumLevelDb(bass))
            throw new ArgumentOutOfRangeException(nameof(level), "测试音量超出允许范围。");
        return Math.Pow(10, level / 20d);
    }

    private float[] CreateSweep(double sampleRate, bool descending, bool quadrature = false)
    {
        double lowHz = bassMode ? 40 : 250;
        double highHz = bassMode ? 115 : 3500;
        double duration = bassMode ? 0.800 : 0.096;
        double fadeSeconds = bassMode ? 0.060 : 0.008;
        double startHz = descending ? highHz : lowHz;
        double slope = (descending ? lowHz - highHz : highHz - lowHz) / duration;
        var sweep = new float[(int)Math.Round(sampleRate * duration)];
        for (int frame = 0; frame < sweep.Length; frame++)
        {
            double time = (double)frame / sampleRate;
            double fade = Math.Min(1, Math.Min(time, duration - time) / fadeSeconds);
            double envelope = 0.5 - 0.5 * Math.Cos(Math.PI * fade);
            double phase = Math.Tau * time * (startHz + 0.5 * slope * time);
            sweep[frame] = (float)(amplitude * envelope * (quadrature ? Math.Cos(phase) : Math.Sin(phase)));
        }
        return sweep;
    }

    internal float[] CreatePreview(int sampleRate, int channels, bool other, TestSound sound = TestSound.Sweep,
        int? frequencyHz = null)
    {
        if (sound != TestSound.Sweep)
            return TestAudio.Generate(sound, bassMode, amplitude, sampleRate, channels, frequencyHz);
        var samples = new float[sampleRate * PreviewMs / 1000 * channels];
        var sweep = CreateSweep(sampleRate, Descending(other, 0));
        int start = sampleRate * 150 / 1000;
        for (int frame = 0; frame < sweep.Length; frame++)
            samples.AsSpan((start + frame) * channels, channels).Fill(sweep[frame]);
        return samples;
    }

    internal float[] CreateOutput(int sampleRate, int channels, bool other)
    {
        var samples = new float[(sampleRate * DurationMs / 1000) * channels];
        for (int repeat = 0; repeat < Repeats; repeat++)
        {
            var sweep = CreateSweep(sampleRate, Descending(other, repeat));
            int start = FrameAt(sampleRate, repeat * 2 + (other ? 1 : 0));
            for (int frame = 0; frame < sweep.Length; frame++)
                samples.AsSpan((start + frame) * channels, channels).Fill(sweep[frame]);
        }
        return samples;
    }

    internal CalibrationResult Analyze(float[] recording, int sampleRate, CalibrationClock capture,
        CalibrationClock reference, int referenceRate, CalibrationClock other, int otherRate,
        CancellationToken cancellationToken) =>
        AnalyzeCore(recording, sampleRate, capture, reference, referenceRate, other, otherRate, false, cancellationToken);

    internal CalibrationResult AnalyzeRemote(float[] recording, int sampleRate, CalibrationClock reference,
        int referenceRate, CalibrationClock other, int otherRate, CancellationToken cancellationToken)
    {
        RemoteAlignment.ValidateRecording(recording, sampleRate, DurationMs, cancellationToken);
        static bool Valid(CalibrationClock clock, int rate) => rate is >= 16000 and <= 192000 &&
            double.IsFinite(clock.OriginMs) && clock.Rate is >= 0.998 and <= 1.002 &&
            clock.JitterMs is >= 0 and <= 0.5;
        if (!Valid(reference, referenceRate) || !Valid(other, otherRate))
            throw new InvalidOperationException("播放设备时钟或采样率无效，无法对齐手机录音。");

        double rate = sampleRate * reference.Rate;
        var capture = RemoteAlignment.ReferenceClock(recording, sampleRate,
            CreateSweep(rate, false), bassMode ? CreateSweep(rate, false, true) : null,
            EmittedMs(reference, referenceRate, 0), EmittedMs(reference, referenceRate, 2 * (Repeats - 1)),
            cancellationToken);
        return AnalyzeCore(recording, sampleRate, capture, reference, referenceRate, other, otherRate, true, cancellationToken);
    }

    private double EmittedMs(CalibrationClock output, int rate, int slot) =>
        output.ToCounter(FrameAt(rate, slot) * 1000.0 / rate);

    private CalibrationResult AnalyzeCore(float[] recording, int sampleRate, CalibrationClock capture,
        CalibrationClock reference, int referenceRate, CalibrationClock other, int otherRate, bool relative,
        CancellationToken cancellationToken)
    {
        var referenceDelays = new double[Repeats];
        var otherDelays = new double[Repeats];
        var differences = new double[Repeats];
        double quality = 1;
        int commonBands = 0b111111;

        double Locate(int slot, CalibrationClock output, int outputRate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool descending = Descending(slot % 2 != 0, slot / 2);
            double effectiveRate = sampleRate * output.Rate / capture.Rate;
            var sweep = CreateSweep(effectiveRate, descending);
            double emitted = EmittedMs(output, outputRate, slot);
            double expectedFrame = capture.ToStream(emitted) * sampleRate / 1000;
            var quadrature = bassMode ? CreateSweep(effectiveRate, descending, true) : null;
            Peak peak;
            try
            {
                peak = Correlate(recording, sampleRate, sweep, quadrature, descending, expectedFrame, relative, cancellationToken);
            }
            catch (InvalidOperationException error)
            {
                string route = slot % 2 == 0 ? "参考输出" : "对比输出";
                throw new InvalidOperationException($"第 {slot / 2 + 1} 轮{route} · {error.Message}", error);
            }
            quality = Math.Min(quality, peak.Quality);
            commonBands &= peak.Bands;
            double delay = capture.ToCounter(peak.Frame * 1000.0 / sampleRate) - emitted;
            if (delay < (relative ? -325 : -5) || delay > (relative ? 325 : 320))
                throw new InvalidOperationException("探测声的到达时间与设备时钟不符或超出可测范围，请检查设备和驱动。");
            return delay;
        }

        for (int repeat = 0; repeat < Repeats; repeat++)
        {
            referenceDelays[repeat] = Locate(repeat * 2, reference, referenceRate);
            otherDelays[repeat] = Locate(repeat * 2 + 1, other, otherRate);
            differences[repeat] = otherDelays[repeat] - referenceDelays[repeat];
            if (relative && Math.Abs(differences[repeat]) > 320)
                throw new InvalidOperationException("两路相对延迟超过 320 ms，无法可靠校准。");
        }

        static double Spread(double[] values) => values.Max() - values.Min();
        double spread = Math.Max(Spread(differences), Math.Max(Spread(referenceDelays), Spread(otherDelays)));
        if (bassMode && (commonBands & (commonBands >> 1)) == 0)
            throw new InvalidOperationException("两路没有足够宽且稳定的共同低频响应，无法估计相对群延迟。");
        if (spread > (bassMode ? 1.5 : 0.8))
            throw new InvalidOperationException("三轮测量的到达时间不一致。请固定麦克风，暂停其他声音并重试。");

        double jitter = Math.Sqrt(capture.JitterMs * capture.JitterMs +
            reference.JitterMs * reference.JitterMs + other.JitterMs * other.JitterMs);
        double confidence = Math.Clamp(quality - (bassMode ? 0.10 : 0.20) * spread - 0.35 * jitter,
            0, bassMode ? 0.90 : 0.98);
        if (confidence < (bassMode ? 0.70 : 0.60))
            throw new InvalidOperationException("探测声或设备时钟的稳定性不足，请保持安静并重新测量。");

        Array.Sort(differences);
        double difference = differences[Repeats / 2];
        string recommendation = Math.Abs(difference) <= Math.Max(bassMode ? 1.0 : 0.3, spread + 2 * jitter)
            ? "两路差值接近测量波动，建议保持原设置。"
            : difference > 0 ? "参考路先到，建议延迟参考路。" : "对比路先到，建议延迟对比路。";
        string scope = bassMode
            ? "低频模式估计 40～115 Hz 的相对群延迟，包含音箱内置滤波和房间影响，不能确定分频点相位。"
            : "宽频模式适用于两路均能播放 250～3500 Hz 的音箱。";
        return new CalibrationResult(difference, confidence,
            $"{recommendation}三轮最大波动 {spread:F2} ms，{(relative ? "播放" : "")}时钟拟合抖动 {jitter:F2} ms。" +
            scope + "测量以设备播放时钟为准，不含主引擎缓冲和分频，建议复测后确认。");
    }

    private static Peak Correlate(float[] samples, int sampleRate, float[] sweep, float[]? quadrature,
        bool descending, double expectedFrame, bool relative, CancellationToken cancellationToken)
    {
        if (!double.IsFinite(expectedFrame) || expectedFrame < 0 || expectedFrame >= samples.Length)
            throw new InvalidOperationException("播放与录音的时间戳无法对齐。");
        int start = (int)Math.Round(expectedFrame - (relative ? 0.330 : 0.030) * sampleRate);
        int end = (int)Math.Round(expectedFrame + 0.330 * sampleRate);
        if (start < 0 || end + sweep.Length > samples.Length)
            throw new InvalidOperationException("录音没有覆盖完整的探测窗口，请检查设备启动和时钟状态。");

        if (quadrature != null)
            return CorrelateBass(samples, sampleRate, sweep, quadrature, descending, start, end, cancellationToken);

        int step = Math.Max(1, sampleRate / 16000);
        int best = start;
        double maximum = 0;
        var scores = new double[(end - start) / step + 1];
        for (int index = 0; index < scores.Length; index++)
        {
            if ((index & 127) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int frame = start + index * step;
            double score = Math.Abs(Dot(samples, frame, sweep, 0, sweep.Length));
            scores[index] = score;
            if (score > maximum)
            {
                maximum = score;
                best = frame;
            }
        }

        double sweepEnergy = Dot(sweep, 0, sweep, 0, sweep.Length);
        double matchedLevel = maximum / Math.Sqrt(sweepEnergy * sweep.Length);
        bool weak = matchedLevel < 0.000025;
        if (matchedLevel < 0.000005 || weak && (best <= start + step || best >= end - step))
            throw WeakSignal(samples, start, end + sweep.Length);
        if (best <= start + step || best >= end - step)
            throw new InvalidOperationException("探测峰在测量窗口边缘，无法可靠估计到达时间。");

        int coarse = best;
        for (int frame = coarse - step; frame <= coarse + step; frame++)
        {
            double score = Math.Abs(Dot(samples, frame, sweep, 0, sweep.Length));
            if (score > maximum)
            {
                maximum = score;
                best = frame;
            }
        }

        double energy = Dot(samples, best, samples, best, sweep.Length);
        double correlation = maximum / Math.Sqrt(energy * sweepEnergy);
        double competitor = 0;
        for (int index = 0; index < scores.Length; index++)
        {
            if (Math.Abs(start + index * step - best) > sampleRate * 0.0008)
                competitor = Math.Max(competitor, scores[index]);
        }
        double contrast = maximum / Math.Max(competitor, 1e-15);
        if (weak && (!double.IsFinite(correlation) || correlation < 0.5 || contrast < 2.5))
            throw WeakSignal(samples, start, end + sweep.Length);
        if (!double.IsFinite(correlation) || correlation < 0.18 || contrast < 1.5)
            throw new InvalidOperationException("探测声被噪声掩盖或存在多个相近强峰。请减少反射、关闭麦克风降噪和回声消除后重试。");

        double left = Math.Abs(Dot(samples, best - 1, sweep, 0, sweep.Length));
        double right = Math.Abs(Dot(samples, best + 1, sweep, 0, sweep.Length));
        double curvature = 2 * maximum - left - right;
        double fraction = curvature > 0 ? Math.Clamp((right - left) / (2 * curvature), -0.5, 0.5) : 0;
        double quality = 0.5 + 0.3 * Math.Min(1, correlation / 0.65) + 0.2 * Math.Min(1, (contrast - 1) / 3);
        return new Peak(best + fraction, quality);
    }

    private static Peak CorrelateBass(float[] samples, int sampleRate, float[] sweep, float[] quadrature,
        bool descending, int start, int end, CancellationToken cancellationToken)
    {
        double Magnitude(int frame, int offset, int count)
        {
            double real = Dot(samples, frame + offset, sweep, offset, count);
            double imaginary = Dot(samples, frame + offset, quadrature, offset, count);
            return Math.Sqrt(real * real + imaginary * imaginary);
        }

        int step = sampleRate / 1000;
        var envelope = new double[(end - start) / step + 1];
        int peakIndex = 0;
        for (int index = 0; index < envelope.Length; index++)
        {
            if ((index & 15) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            envelope[index] = Magnitude(start + index * step, 0, sweep.Length);
            if (envelope[index] > envelope[peakIndex])
                peakIndex = index;
        }

        double maximum = envelope[peakIndex];
        double sweepEnergy = Dot(sweep, 0, sweep, 0, sweep.Length);
        double matchedLevel = maximum / Math.Sqrt(sweepEnergy * sweep.Length);
        bool weak = matchedLevel < 0.000015;
        if (matchedLevel < 0.000005 || weak && (peakIndex <= 1 || peakIndex >= envelope.Length - 2))
            throw WeakSignal(samples, start, end + sweep.Length);
        if (peakIndex <= 1 || peakIndex >= envelope.Length - 2)
            throw new InvalidOperationException("低频探测峰位于测量窗口边缘，无法确认到达时间。");

        int best = start + peakIndex * step;
        double energy = Dot(samples, best, samples, best, sweep.Length);
        double correlation = maximum / Math.Sqrt(energy * sweepEnergy);
        double competitor = 0;
        double shoulder = 0;
        for (int index = 0; index < envelope.Length; index++)
        {
            int distance = Math.Abs(index - peakIndex) * step;
            if (distance >= sampleRate * 0.024)
                competitor = Math.Max(competitor, envelope[index]);
            if (distance >= sampleRate * 0.012)
                shoulder = Math.Max(shoulder, envelope[index]);
        }
        double contrast = maximum / Math.Max(competitor, 1e-15);
        if (weak && (!double.IsFinite(correlation) || correlation < 0.5 || contrast < 2.5))
            throw WeakSignal(samples, start, end + sweep.Length);
        if (!double.IsFinite(correlation) || correlation < 0.25 || contrast < 1.6 || shoulder > 0.83 * maximum)
            throw new InvalidOperationException("低频峰过宽、过弱或存在多个强峰。请避开持续低频噪声、驻波和强反射后复测。");

        Span<double> levels = stackalloc double[6];
        double total = 0;
        double strongest = 0;
        for (int band = 0; band < levels.Length; band++)
        {
            int offset = sweep.Length * band / levels.Length;
            int length = sweep.Length * (band + 1) / levels.Length - offset;
            double level = Magnitude(best, offset, length);
            levels[descending ? levels.Length - 1 - band : band] = level;
            total += level;
            strongest = Math.Max(strongest, level);
        }

        int bands = 0;
        for (int band = 0; band < levels.Length; band++)
            if (levels[band] >= 0.30 * strongest)
                bands |= 1 << band;
        double coherence = maximum / total;
        if ((bands & (bands >> 1) & (bands >> 2)) == 0 || coherence < 0.75)
            throw new InvalidOperationException("低频有效带宽过窄或各频段相位不一致，无法排除窄带假峰。");

        double left = envelope[peakIndex - 1];
        double right = envelope[peakIndex + 1];
        double curvature = 2 * maximum - left - right;
        double offsetFrames = curvature > 0 ? step * Math.Clamp((right - left) / (2 * curvature), -0.5, 0.5) : 0;
        double quality = 0.50 + 0.22 * Math.Min(1, correlation / 0.6)
            + 0.18 * Math.Min(1, (contrast - 1) / 3) + 0.10 * Math.Min(1, coherence);
        return new Peak(best + offsetFrames, quality, bands);
    }

    private static InvalidOperationException WeakSignal(float[] samples, int start, int end)
    {
        float peak = 0;
        for (int frame = start; frame < end; frame++)
            peak = Math.Max(peak, Math.Abs(samples[frame]));
        if (peak < 0.0001f)
        {
            float overall = samples.Max(Math.Abs);
            if (overall < 0.000001f)
                return new InvalidOperationException("麦克风没有信号。请点「测试麦克风」并说话，检查插头和硬件静音，或更换输入。");
            if (overall < 0.0001f)
                return new InvalidOperationException($"整段录音接近静音，峰值 {20 * Math.Log10(overall):F1} dBFS。请先点「测试麦克风」并说话，检查麦杆、闭麦键或换用其他输入。");
            return new InvalidOperationException("仅此探测时段接近静音，其他时段有输入。请试听该路并检查麦克风降噪、回声消除和接线。");
        }
        string action = peak < 0.01
            ? "先试听这一侧，声音偏小时将测试音量调高 3 dB 后重测。"
            : "环境声或降噪可能遮住了扫频，请暂停播放并关闭麦克风降噪和回声消除。";
        return new InvalidOperationException($"未识别到扫频，麦克风峰值 {20 * Math.Log10(peak):F1} dBFS。{action}");
    }

    private static float Dot(float[] first, int firstOffset, float[] second, int secondOffset, int count)
    {
        int width = Vector<float>.Count;
        var partial = Vector<float>.Zero;
        int index = 0;
        for (; index <= count - width; index += width)
            partial += new Vector<float>(first, firstOffset + index) * new Vector<float>(second, secondOffset + index);
        float result = Vector.Sum(partial);
        for (; index < count; index++)
            result += first[firstOffset + index] * second[secondOffset + index];
        return result;
    }
}
