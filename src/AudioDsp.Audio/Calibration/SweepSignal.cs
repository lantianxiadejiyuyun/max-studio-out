using AudioDsp.Core;
using System.Numerics;

namespace AudioDsp.Audio;

public sealed record ResponsePoint(double Frequency, double MeasuredDb, double PredictedDb);
public enum SweepChannel
{
    Stereo,
    Left,
    Right
}

public sealed record SweepResult(ResponsePoint[] Points, EqBand[] Corrections, double SignalToNoiseDb)
{
    public double LevelDb { get; init; } = double.NaN;
    public double? AmbientDb { get; init; }
    public int OutputSampleRate { get; init; } = 48000;
    public SweepChannel Channel { get; init; } = SweepChannel.Stereo;
}

internal sealed class SweepSignal
{
    internal const int DurationMs = 5500;
    private const int StartMs = 700;
    private const int Seconds = 4;
    private readonly int low;
    private readonly int high;
    private readonly double amplitude;
    private double outputTrimDb;

    internal SweepSignal(int lowHz, int highHz, int levelDb)
    {
        if (lowHz is < 20 or > 10000 || highHz > 20000 || highHz < lowHz * 2)
            throw new ArgumentException("扫频范围为 20～20000 Hz，终点至少为起点的两倍。");
        if (levelDb is < -54 or > -18)
            throw new ArgumentOutOfRangeException(nameof(levelDb), "扫频音量应在 −54 至 −18 dBFS 之间。");
        low = lowHz;
        high = highHz;
        amplitude = Math.Pow(10, levelDb / 20d);
    }

    internal void ValidateRate(int sampleRate)
    {
        int limit = DelayCalibration.SweepLimitHz(sampleRate);
        if (sampleRate is < 16000 or > 192000 || high > limit)
            throw new InvalidOperationException($"设备采样率为 {sampleRate} Hz，请将扫频终点降到 {limit} Hz 以内。");
    }

    private float[] Reference(int rate)
    {
        var samples = new float[rate * DurationMs / 1000];
        int start = rate * StartMs / 1000;
        int frames = rate * Seconds;
        double scale = Seconds / Math.Log((double)high / low);
        for (int frame = 0; frame < frames; frame++)
        {
            double time = (double)frame / rate;
            double phase = Math.Tau * low * scale * (Math.Exp(time / scale) - 1);
            double fade = Math.Min(1, Math.Min(frame, frames - frame - 1) / (0.06 * rate));
            samples[start + frame] = (float)(amplitude * (0.5 - 0.5 * Math.Cos(Math.PI * fade)) * Math.Sin(phase));
        }
        return samples;
    }

    internal float[] CreateOutput(int rate, int channels, OutputSettings output, SweepChannel channel = SweepChannel.Stereo)
    {
        ValidateRate(rate);
        if (channels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(channels));
        if ((output.HighPass.Enabled && output.HighPass.Frequency >= high) ||
            (output.LowPass.Enabled && output.LowPass.Frequency <= low))
            throw new InvalidOperationException("扫频范围在当前分频通带之外，请按此路分频设置选择范围。");
        var mono = Reference(rate);
        var stereo = new float[mono.Length * 2];
        for (int frame = 0; frame < mono.Length; frame++)
        {
            stereo[2 * frame] = channel == SweepChannel.Right ? 0 : mono[frame];
            stereo[2 * frame + 1] = channel == SweepChannel.Left ? 0 : mono[frame];
        }
        var processor = new DspProcessor(rate, output with { GainDb = 0, DelayMs = 0, Invert = false });
        processor.Process(stereo, 1);
        double peak = stereo.Max(Math.Abs);
        if (!double.IsFinite(peak) || peak < amplitude / 100)
            throw new InvalidOperationException("分频或均衡后扫频信号异常，请检查本路设置。");
        double trim = Math.Min(1, amplitude / peak);
        outputTrimDb = 20 * Math.Log10(trim);
        if (channels == 1)
        {
            for (int index = 0; index < mono.Length; index++)
            {
                int source = 2 * index + (channel == SweepChannel.Right ? 1 : 0);
                mono[index] = (float)(stereo[source] * trim);
            }
            return mono;
        }
        for (int index = 0; index < stereo.Length; index++)
            stereo[index] = (float)(stereo[index] * trim);
        return stereo;
    }

    internal SweepResult Analyze(float[] recording, int sampleRate, int outputRate, OutputSettings output,
        CancellationToken cancellationToken, AmbientNoise? ambient = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateRate(sampleRate);
        ValidateRate(outputRate);
        if (ambient != null && ambient.SampleRate != sampleRate)
            throw new InvalidOperationException("麦克风采样率已变化，请重新采集环境底噪后再扫频。");
        if (recording == null || recording.Length != sampleRate * DurationMs / 1000)
            throw new InvalidOperationException("扫频录音不完整，请重新测量。");
        double peak = 0;
        foreach (float value in recording)
        {
            if (!float.IsFinite(value) || Math.Abs(value) >= 0.99)
                throw new InvalidOperationException("麦克风过载或输入异常，请降低音量后重测。");
            peak = Math.Max(peak, Math.Abs(value));
        }
        if (peak < 0.0001)
            throw new InvalidOperationException("麦克风接近静音，请先测试麦克风，检查接线、闭麦键和录音权限。");
        double background = Math.Max(Variance(recording.AsSpan(sampleRate / 10, sampleRate / 2)),
            ambient?.MeanSquare ?? 0);
        double response = Variance(recording.AsSpan(sampleRate * StartMs / 1000, sampleRate * Seconds));
        double snr = 10 * Math.Log10(Math.Max(1e-14, response - background) / Math.Max(background, 1e-14));
        if (snr < 10 || response < 1e-10)
            throw new InvalidOperationException("扫频信号与背景噪声区分不足，请暂停其他声音、关闭麦克风降噪并重测。");

        int steps = (int)Math.Ceiling(12 * Math.Log2((double)high / low));
        var frequencies = Enumerable.Range(0, steps + 1)
            .Select(index => low * Math.Pow((double)high / low, (double)index / steps)).ToArray();
        var reference = BandPowers(Reference(sampleRate), sampleRate, frequencies, cancellationToken);
        var measured = BandPowers(recording, sampleRate, frequencies, cancellationToken);
        var relative = new double[frequencies.Length];
        for (int index = 0; index <= steps; index++)
        {
            int section = Math.Min(Seconds - 1, index * Seconds / steps);
            int remote = section < 2 ? Seconds - 1 : 0;
            double signal = measured[section, index];
            double hz = frequencies[index];
            double noise = Math.Max(measured[remote, index], ambient?.BandPower(hz) ?? 0);
            bool passband = (!output.HighPass.Enabled || hz >= output.HighPass.Frequency) &&
                (!output.LowPass.Enabled || hz <= output.LowPass.Frequency);
            relative[index] = passband && signal > 10 * noise && signal > reference[section, index] * 1e-10
                ? 10 * Math.Log10((signal - noise) / reference[section, index]) : double.NaN;
        }
        var valid = relative.Where(double.IsFinite).Order().ToArray();
        if (valid.Length < Math.Max(7, frequencies.Length * 0.6))
            throw new InvalidOperationException("有效扫频频段不足，请按分频通带缩小范围，确认麦克风能拾取该音箱。");
        double median = (valid[(valid.Length - 1) / 2] + valid[valid.Length / 2]) / 2;
        var points = frequencies.Select((hz, index) =>
            new ResponsePoint(hz, relative[index] - median, relative[index] - median)).ToArray();
        var corrections = SuggestCuts(points, outputRate, output.Eq.Count(band => !band.Enabled));
        cancellationToken.ThrowIfCancellationRequested();
        return new SweepResult(points, corrections, snr)
        {
            LevelDb = median - outputTrimDb,
            AmbientDb = ambient?.LevelDb,
            OutputSampleRate = outputRate
        };
    }

    private static double Variance(ReadOnlySpan<float> samples)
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

    private static EqBand[] SuggestCuts(ResponsePoint[] points, int rate, int available)
    {
        var cuts = new List<EqBand>();
        var filter = new OutputSettings();
        while (cuts.Count < available)
        {
            EqBand? best = null;
            double[]? bestResponse = null;
            double bestImprovement = 0;
            for (int index = 2; index < points.Length - 2; index++)
            {
                var center = points[index];
                double peak = center.PredictedDb;
                if (!double.IsFinite(peak) || peak < 3 || peak < points[index - 1].PredictedDb ||
                    peak < points[index + 1].PredictedDb || center.PredictedDb - center.MeasuredDb < -1.5)
                    continue;
                int left = index, right = index;
                while (left > 0 && points[left].PredictedDb > peak / 2) left--;
                while (right < points.Length - 1 && points[right].PredictedDb > peak / 2) right++;
                if (!(points[left].PredictedDb <= peak / 2 && points[right].PredictedDb <= peak / 2) ||
                    right - left < 4 || points[index + 1].PredictedDb < peak * 0.5 ||
                    points[index - 1].PredictedDb < peak * 0.5)
                    continue;
                double width = points[right].Frequency - points[left].Frequency;
                double quality = Math.Round(Math.Clamp(center.Frequency / width, 0.8, 5), 2);
                double cut = Math.Min(6 + center.PredictedDb - center.MeasuredDb, peak * 0.8);
                var band = new EqBand(true, Math.Round(center.Frequency), -Math.Round(cut, 1), quality);
                filter.Eq[0] = band;
                double improvement = 0;
                var predicted = new double[points.Length];
                for (int slot = 0; slot < points.Length; slot++)
                {
                    var point = points[slot];
                    double delta = 20 * Math.Log10(DspResponse.Evaluate(filter, rate, point.Frequency).Magnitude);
                    predicted[slot] = point.PredictedDb + delta;
                    if (double.IsFinite(point.PredictedDb))
                        improvement += point.PredictedDb * point.PredictedDb - predicted[slot] * predicted[slot];
                }
                if (improvement <= bestImprovement) continue;
                best = band;
                bestResponse = predicted;
                bestImprovement = improvement;
            }
            if (best == null) break;
            cuts.Add(best);
            for (int index = 0; index < points.Length; index++)
                points[index] = points[index] with { PredictedDb = bestResponse![index] };
        }
        return cuts.ToArray();
    }

    private static double[,] BandPowers(float[] samples, int rate, double[] frequencies, CancellationToken token)
    {
        var spectrum = new Complex[SweepSpectrum.Size(rate)];
        var power = new double[Seconds, frequencies.Length];
        try
        {
            for (int section = 0; section < Seconds; section++)
            {
                token.ThrowIfCancellationRequested();
                int offset = rate * (StartMs - 350) / 1000 + section * rate;
                SweepSpectrum.Transform(samples.AsSpan(offset, 2 * rate), spectrum, token);
                for (int index = 0; index < frequencies.Length; index++)
                {
                    var (first, last) = SweepSpectrum.Bins(rate, frequencies[index]);
                    double sum = 0;
                    for (int bin = first; bin <= last; bin++)
                        sum += SweepSpectrum.Power(spectrum[bin]);
                    power[section, index] = sum;
                }
            }
            return power;
        }
        finally { Array.Clear(spectrum); }
    }
}

internal static class SweepSpectrum
{
    private static readonly double HalfWidth = Math.Pow(2, 1d / 12);

    internal static int Size(int rate) => (int)BitOperations.RoundUpToPowerOf2((uint)(2 * rate));

    internal static (int First, int Last) Bins(int rate, double hz)
    {
        double center = hz * ((double)Size(rate) / rate);
        return ((int)Math.Ceiling(center / HalfWidth), (int)Math.Floor(center * HalfWidth));
    }

    internal static double Power(Complex value) => value.Real * value.Real + value.Imaginary * value.Imaginary;

    internal static void Transform(ReadOnlySpan<float> samples, Complex[] spectrum, CancellationToken token, double mean = 0)
    {
        int fade = samples.Length / 20;
        for (int frame = 0; frame < samples.Length; frame++)
        {
            int distance = Math.Min(frame, samples.Length - 1 - frame);
            double window = distance >= fade ? 1 : 0.5 - 0.5 * Math.Cos(Math.PI * distance / fade);
            spectrum[frame] = (samples[frame] - mean) * window;
        }
        spectrum.AsSpan(samples.Length).Clear();
        Fourier.Transform(spectrum, inverse: false, token);
    }
}
