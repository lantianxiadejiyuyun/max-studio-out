using System.Numerics;
using AudioDsp.Core;

namespace AudioDsp.Audio;

internal sealed class NoiseReducer
{
    private readonly int rate, size, hop;
    private readonly Vector2[] input, output;
    private readonly Complex[] spectrum;
    private readonly double[] window, noise, power, average, gains;
    private readonly double detection, attack, release;
    private double[]? loaded;
    private double floor;
    private int reduction, position, primed, mix;

    internal static int Size(int rate) => NoiseProfile.WindowSize(rate);

    internal NoiseReducer(int rate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);
        this.rate = rate;
        size = Size(rate);
        hop = size / 2;
        input = new Vector2[size];
        output = new Vector2[size];
        spectrum = new Complex[size];
        window = Window(size);
        noise = new double[hop + 1];
        power = new double[hop + 1];
        average = new double[hop + 1];
        gains = new double[hop + 1];
        Array.Fill(gains, 1);
        detection = 1 - Math.Exp(-hop / (0.030 * rate));
        attack = 1 - Math.Exp(-hop / (0.004 * rate));
        release = 1 - Math.Exp(-hop / (0.050 * rate));
    }

    private static double[] Window(int size)
    {
        var window = new double[size];
        for (int frame = 0; frame < size; frame++)
            window[frame] = Math.Sin(Math.PI * (frame + 0.5) / size);
        return window;
    }

    private static double MagnitudeSquared(Complex value) =>
        value.Real * value.Real + value.Imaginary * value.Imaginary;

    private static void StereoPower(Complex[] spectrum, double[] power)
    {
        int size = spectrum.Length;
        double scale = 1.0 / (size * size);
        power[0] = MagnitudeSquared(spectrum[0]) * scale;
        for (int bin = 1; bin < size / 2; bin++)
            power[bin] = (MagnitudeSquared(spectrum[bin]) + MagnitudeSquared(spectrum[^bin])) * scale;
        power[^1] = MagnitudeSquared(spectrum[size / 2]) * scale;
    }

    internal static NoiseProfile Learn(ReadOnlySpan<float> stereo, string inputId, bool loopback,
        int sampleRate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(inputId);
        if (sampleRate is not (44100 or 48000 or 96000))
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "底噪采样率应为 44100、48000 或 96000 Hz。");
        int frames = stereo.Length / 2;
        if ((stereo.Length & 1) != 0 || frames < sampleRate * 2)
            throw new InvalidOperationException("底噪片段不完整，请连续采集约 3 秒的双声道音频。");

        double energy = 0, sumLeft = 0, sumRight = 0, peak = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            if ((frame & 4095) == 0) token.ThrowIfCancellationRequested();
            double left = stereo[frame * 2], right = stereo[frame * 2 + 1];
            if (!double.IsFinite(left) || !double.IsFinite(right))
                throw new InvalidOperationException("输入包含异常采样值，请检查音源后重新采集。");
            peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
            energy += left * left + right * right;
            sumLeft += left;
            sumRight += right;
        }
        double mean = energy / stereo.Length;
        if (peak >= 0.99 || mean > 0.032)
            throw new InvalidOperationException("输入过载或电平过高，请降低输入音量并暂停播放后重新采集。");
        if (mean < 1e-11)
            throw new InvalidOperationException("输入为数字静音或接近静音，无需对这段声音降噪。");
        if (sumLeft * sumLeft + sumRight * sumRight > 0.5 * frames * energy)
            throw new InvalidOperationException("输入有异常直流偏移，请检查音源后重新采集。");
        if (peak * peak > 200 * mean)
            throw new InvalidOperationException("检测到突发声音，请在底噪稳定时重新采集。");

        const int sections = 12;
        int size = Size(sampleRate), hop = size / 2, bins = hop + 1;
        int windows = (frames - size) / hop + 1;
        var window = Window(size);
        var spectrum = new Complex[size];
        var power = new double[bins];
        var levels = new double[sections];
        var bands = new double[sections * bins];
        var profile = new double[bins];
        for (int section = 0; section < sections; section++)
        {
            int first = section * windows / sections;
            int end = (section + 1) * windows / sections;
            for (int block = first; block < end; block++)
            {
                int start = block * hop * 2;
                for (int frame = 0; frame < size; frame++)
                {
                    int index = start + frame * 2;
                    spectrum[frame] = new Complex(stereo[index], stereo[index + 1]) * window[frame];
                }
                Fourier.Transform(spectrum, false, token);
                StereoPower(spectrum, power);
                for (int bin = 0; bin < bins; bin++)
                    bands[section * bins + bin] += power[bin];
            }
            for (int bin = 0; bin < bins; bin++)
            {
                double value = bands[section * bins + bin] /= end - first;
                levels[section] += value;
                profile[bin] += value / sections;
            }
        }

        const string unsuitable = "检测到音乐、说话声或明显变化的声音，请暂停播放，只保留稳定底噪后重新采集。";
        if (levels.Min() <= 0 || levels.Max() > levels.Min() * 4)
            throw new InvalidOperationException(unsuitable);
        double total = profile.Sum(), variation = 0;
        for (int section = 0; section < sections; section++)
        {
            for (int bin = 0; bin < bins; bin++)
                variation += Math.Abs(bands[section * bins + bin] / levels[section] - profile[bin] / total);
        }
        if (variation / (2 * sections) > 0.30)
            throw new InvalidOperationException(unsuitable);

        int tones = 0;
        for (int bin = (int)Math.Ceiling(250.0 * size / sampleRate); bin * sampleRate <= 5000 * size; bin++)
        {
            if (profile[bin] <= profile[bin - 1] || profile[bin] < profile[bin + 1]) continue;
            double share = (profile[bin - 1] + profile[bin] + profile[bin + 1]) / total;
            if (share > 0.75 || (share > 0.12 && ++tones >= 2))
                throw new InvalidOperationException(unsuitable);
        }

        Span<double> values = stackalloc double[sections];
        for (int bin = 0; bin < bins; bin++)
        {
            for (int section = 0; section < sections; section++)
                values[section] = bands[section * bins + bin];
            values.Sort();
            double sum = 0;
            for (int section = 2; section < sections - 2; section++) sum += values[section];
            profile[bin] = sum / (sections - 4);
        }
        token.ThrowIfCancellationRequested();
        return new NoiseProfile(inputId, loopback, sampleRate, 10 * Math.Log10(mean), profile);
    }

    private static double LocalPower(double[] values, int bin) =>
        2 * values[bin] + values[Math.Max(0, bin - 1)] + values[Math.Min(values.Length - 1, bin + 1)];

    private bool Configure(NoiseSettings? settings)
    {
        if (settings is not { Enabled: true, Profile: { Powers: { } powers } profile } ||
            profile.SampleRate != rate || powers.Length != noise.Length ||
            !double.IsFinite(profile.LevelDb) || profile.LevelDb is < -160 or > 0)
            return false;
        if (!ReferenceEquals(powers, loaded))
        {
            double total = 0;
            foreach (double value in powers)
            {
                if (!double.IsFinite(value) || value is < 0 or > 1) return false;
                total += value;
            }
            if (total == 0) return false;
            for (int bin = 0; bin < noise.Length; bin++)
                noise[bin] = LocalPower(powers, bin);
            loaded = powers;
        }
        int strength = Math.Clamp(settings.ReductionDb, 3, 24);
        if (strength != reduction)
        {
            reduction = strength;
            floor = Math.Pow(10, -strength / 20.0);
        }
        return true;
    }

    internal void Process(Span<float> stereo, NoiseSettings? settings)
    {
        if ((stereo.Length & 1) != 0)
            throw new ArgumentException("需要完整的双声道采样帧。", nameof(stereo));
        bool enabled = Configure(settings);
        if (!enabled && mix == 0)
        {
            if (primed != 0) Reset();
            return;
        }

        for (int index = 0; index < stereo.Length; index += 2)
        {
            float left = stereo[index], right = stereo[index + 1];
            var dry = Bound(new Vector2(float.IsFinite(left) ? left : 0, float.IsFinite(right) ? right : 0));
            var wet = output[position];
            output[position] = Vector2.Zero;
            input[position] = dry;
            position = (position + 1) & (size - 1);
            if (position == 0 || position == hop) FilterFrame();

            if (primed < size) primed++;
            else if (enabled) mix = Math.Min(hop, mix + 1);
            else mix--;
            float amount = (float)mix / hop;
            var result = Bound(Vector2.Lerp(dry, wet, amount * amount * (3 - 2 * amount)));
            stereo[index] = result.X;
            stereo[index + 1] = result.Y;
            if (!enabled && mix == 0)
            {
                Reset();
                return;
            }
        }
    }

    private static Vector2 Bound(Vector2 sample)
    {
        float peak = Math.Max(Math.Abs(sample.X), Math.Abs(sample.Y));
        return peak > 1 ? sample / peak : sample;
    }

    private void FilterFrame()
    {
        for (int frame = 0; frame < size; frame++)
        {
            var sample = input[(position + frame) & (size - 1)];
            spectrum[frame] = new Complex(sample.X, sample.Y) * window[frame];
        }
        Fourier.Transform(spectrum, false);
        StereoPower(spectrum, power);
        for (int bin = 0; bin <= hop; bin++)
        {
            double current = LocalPower(power, bin);
            average[bin] += detection * (current - average[bin]);
            double ratio = Math.Max(average[bin], current * 0.5) / Math.Max(noise[bin], 1e-24);
            double pass = Math.Clamp((ratio - 1.25) / 4.75, 0, 1);
            double target = floor + (1 - floor) * pass * pass * (3 - 2 * pass);
            double gain = gains[bin];
            gain += (target - gain) * (target > gain ? attack : release);
            gains[bin] = gain;
            spectrum[bin] *= gain;
            if (bin != 0 && bin != hop) spectrum[^bin] *= gain;
        }
        Fourier.Transform(spectrum, true);
        for (int frame = 0; frame < size; frame++)
        {
            var sample = spectrum[frame] * (window[frame] / size);
            output[(position + frame) & (size - 1)] += new Vector2((float)sample.Real, (float)sample.Imaginary);
        }
    }

    private void Reset()
    {
        position = primed = mix = 0;
        Array.Clear(input);
        Array.Clear(output);
        Array.Clear(average);
        Array.Fill(gains, 1);
    }
}
