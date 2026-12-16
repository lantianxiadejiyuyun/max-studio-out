using System.Numerics;

namespace AudioDsp.Audio;

public enum TestSound { Sweep, Sine, PinkNoise, WhiteNoise, Beat, Melody, LeftRight }

internal static class TestAudio
{
    internal static float[] Generate(TestSound sound, bool bass, double amplitude, int rate, int channels, int? frequencyHz)
    {
        if (sound == TestSound.LeftRight && channels != 2)
            throw new InvalidOperationException("此输出只有一个声道。请改用其他测试声音，或选择立体声设备。");

        int start = rate * 150 / 1000;
        int length = rate * 1600 / 1000;
        var samples = new float[(start + length + rate / 5) * channels];
        double mainHz = bass ? 80 : 440;
        void Tone(int offsetMs, int durationMs, double frequency, double decay = 0, int? side = null)
        {
            int offset = start + rate * offsetMs / 1000;
            int count = rate * durationMs / 1000;
            int ramp = rate * (bass ? 45 : 12) / 1000;
            for (int frame = 0; frame < count; frame++)
            {
                double time = (double)frame / rate;
                double level = Envelope(frame, count, ramp) * Math.Exp(-decay * time);
                float value = (float)(level * Math.Sin(Math.Tau * frequency * time));
                int index = (offset + frame) * channels;
                if (side is int channel) samples[index + channel] = value;
                else samples.AsSpan(index, channels).Fill(value);
            }
        }

        switch (sound)
        {
            case TestSound.Sine:
                int frequency = frequencyHz ?? (int)mainHz;
                if (frequency < (bass ? 40 : 250) || frequency > (bass ? 115 : 3500))
                    throw new ArgumentOutOfRangeException(nameof(frequencyHz), "纯音频率超出当前测试范围。");
                Tone(0, 1600, frequency);
                break;
            case TestSound.PinkNoise:
            case TestSound.WhiteNoise:
                Noise(samples.AsSpan(start * channels, length * channels), rate, channels, bass, sound == TestSound.PinkNoise);
                break;
            case TestSound.Beat:
                for (int beat = 0; beat < 4; beat++)
                    Tone(beat * 400, bass ? 260 : 130, bass ? 70 : 880, bass ? 9 : 24);
                break;
            case TestSound.Melody:
                double[] notes = [440, 554.365, 659.255, 493.883, 587.33, 440];
                for (int note = 0; note < notes.Length; note++)
                    Tone(250 * note, note == notes.Length - 1 ? 350 : 230, notes[note] / (bass ? 8 : 1), 3);
                break;
            case TestSound.LeftRight:
                Tone(0, 650, mainHz, side: 0);
                Tone(950, 650, mainHz, side: 1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(sound));
        }

        double scale = amplitude / samples.Max(Math.Abs);
        for (int index = 0; index < samples.Length; index++)
            samples[index] = (float)(samples[index] * scale);
        return samples;
    }

    private static double Envelope(int frame, int count, int ramp)
    {
        int distance = Math.Min(frame, count - 1 - frame);
        return distance >= ramp ? 1 : 0.5 - 0.5 * Math.Cos(Math.PI * distance / ramp);
    }

    private static void Noise(Span<float> samples, int rate, int channels, bool bass, bool pink)
    {
        int count = samples.Length / channels;
        var spectrum = new Complex[BitOperations.RoundUpToPowerOf2((uint)count)];
        double binHz = (double)rate / spectrum.Length;
        int first = (int)Math.Ceiling((bass ? 40 : 250) / binHz);
        int last = (int)Math.Floor((bass ? 115 : 3500) / binHz);
        var random = new Random(3107);
        for (int bin = first; bin <= last; bin++)
        {
            double angle = Math.Tau * random.NextDouble();
            double weight = pink ? 1 / Math.Sqrt(bin) : 1;
            spectrum[bin] = Complex.FromPolarCoordinates(weight, angle);
            spectrum[^bin] = Complex.Conjugate(spectrum[bin]);
        }
        Fourier.Transform(spectrum, inverse: true);
        for (int frame = 0; frame < count; frame++)
        {
            float value = (float)(spectrum[frame].Real * Envelope(frame, count, rate / 16));
            samples.Slice(frame * channels, channels).Fill(value);
        }
    }

}

internal static class Fourier
{
    internal static void Transform(Complex[] values, bool inverse, CancellationToken cancellationToken = default)
    {
        int reversed = 0;
        for (int index = 1; index < values.Length; index++)
        {
            int bit = values.Length / 2;
            while ((reversed & bit) != 0)
            {
                reversed ^= bit;
                bit >>= 1;
            }
            reversed |= bit;
            if (index < reversed)
                (values[index], values[reversed]) = (values[reversed], values[index]);
        }
        for (int width = 2; width <= values.Length; width *= 2)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = Complex.FromPolarCoordinates(1, (inverse ? Math.Tau : -Math.Tau) / width);
            for (int start = 0; start < values.Length; start += width)
            {
                var phase = Complex.One;
                for (int index = start; index < start + width / 2; index++)
                {
                    var even = values[index];
                    var odd = values[index + width / 2] * phase;
                    values[index] = even + odd;
                    values[index + width / 2] = even - odd;
                    phase *= step;
                }
            }
        }
    }
}
