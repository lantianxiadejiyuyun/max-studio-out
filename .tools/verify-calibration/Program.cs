using AudioDsp.Audio;

int checks = 0;
void Check(bool success, string label)
{
    if (!success) throw new InvalidOperationException(label);
    checks++;
}
void Reject(Action call, string expected)
{
    try { call(); }
    catch (Exception error) when (error.Message.Contains(expected)) { checks++; return; }
    throw new Exception($"Not rejected: {expected}");
}
var clock = new CalibrationClock(61700, 1, 0.005);
foreach (bool bass in new[] { false, true })
{
    var normal = DelayCalibration.DefaultLevelDb(bass);
    var maximum = DelayCalibration.MaximumLevelDb(bass);
    Reject(() => new CalibrationSignal(bass, maximum + 1), "超出");
    Reject(() => new CalibrationSignal(bass, -55), "超出");
    foreach (var rate in new[] { 44100, 48000, 96000 })
    {
        for (int level = -54; level <= maximum; level += 3)
        {
            var signal = new CalibrationSignal(bass, level);
            var preview = signal.CreatePreview(rate, 2, true);
            Check(Math.Abs(20 * Math.Log10(preview.Max(Math.Abs)) - level) < 0.01, "peak");
            Check(preview.Take(rate / 4).All(sample => sample == 0) && preview.TakeLast(rate / 4).All(sample => sample == 0), "padding");
            Check(preview.Length == rate * signal.PreviewMs / 1000 * 2, "duration");
        }
    }
    foreach (var level in new[] { -54, normal, maximum })
    {
        const int rate = 48000;
        var signal = new CalibrationSignal(bass, level);
        var first = signal.CreateOutput(rate, 1, false);
        var other = signal.CreateOutput(rate, 1, true);
        var samples = new float[first.Length];
        CalibrationResult Analyze() => signal.Analyze(samples, rate, clock, clock, rate, clock, rate, default);
        Reject(() => Analyze(), "第 1 轮参考输出 · 麦克风没有信号");
        var delay = level == normal ? -197 : 197;
        const int baseline = 866;
        for (int frame = 0; frame < samples.Length - baseline; frame++)
            samples[frame + baseline] = first[frame] * 0.18f;
        Reject(() => Analyze(), "第 1 轮对比输出");
        for (int frame = 0; frame < samples.Length - baseline - delay; frame++)
            samples[frame + baseline + delay] += other[frame] * 0.20f;
        var measured = Analyze();
        double expected = delay / 48d;
        Console.WriteLine($"Bass={bass} Level={level} dBFS actual={measured.DifferenceMs:F5}ms expected={expected:F5}ms confidence={measured.Confidence:F2}");
        Check(Math.Abs(measured.DifferenceMs - expected) < (bass ? 0.08 : 0.01), "delay");
        Check(measured.Confidence >= 0.7, "confidence");
        Array.Fill(samples, 0.0000001f);
        Reject(() => Analyze(), "没有信号");
        var random = new Random(45678);
        for (int frame = 0; frame < samples.Length; frame++)
            samples[frame] = random.NextSingle() * 0.02f - 0.01f;
        Reject(() => Analyze(), "第 1 轮参考输出");
    }
}
Check(DelayCalibration.CombineChannels([1, 2], [-1, -2]).SequenceEqual(new float[] { 1, 2 }), "opposite stereo");
Check(DelayCalibration.CombineChannels([0, 0], [1, 2]).SequenceEqual(new float[] { 1, 2 }), "one channel silent");
Check(DelayCalibration.CombineChannels([1, 2], [1, 3]).SequenceEqual(new float[] { 1, 2.5f }), "stereo mean");
foreach (int rate in new[] { 16000, 44100, 48000, 96000, 192000 })
{
    var silent = new MicrophoneCheck(rate);
    var impulse = new MicrophoneCheck(rate);
    var noise = new MicrophoneCheck(rate);
    var clipped = new MicrophoneCheck(rate);
    var dc = new MicrophoneCheck(rate);
    var speech = new MicrophoneCheck(rate);
    var generator = new Random(rate);
    for (int frame = 0; frame < rate; frame++)
    {
        float sample = (float)Math.Sin(Math.Tau * 500 * frame / rate) * 0.03f;
        silent.Add(0, 0);
        impulse.Add(frame == 2 ? 0.3f : 0, 0);
        noise.Add((generator.NextSingle() - 0.5f) * 0.000044f, 0);
        clipped.Add(frame == 2000 ? 0.995f : sample, 0);
        dc.Add(0.003f, 0.32f);
        speech.Add(0, sample);
    }
    Check(!silent.Result().Detected && silent.Result().Peak == 0, "silent input");
    Check(!impulse.Result().Detected, "one transient");
    Check(!noise.Result().Detected && noise.Result().Message.Contains("接近静音"), "noise-only input");
    Check(!clipped.Result().Detected && clipped.Result().Message.Contains("过载"), "clip warning");
    Check(!dc.Result().Detected, "stationary bias");
    Check(speech.Result().Detected && speech.Result().Peak > 0.029, "second channel input");
}
foreach (bool bass in new[] {false,true})
{
    const int rate = 48000;
    var signal = new CalibrationSignal(bass, -18);
    var samples = signal.CreateOutput(rate, 1, false);
    var second = signal.CreateOutput(rate, 1, true);
    var input = new float[samples.Length];
    CalibrationResult ReadWeak() => signal.Analyze(input, rate, clock, clock, rate, clock, rate, default);
    var generator = new Random(3355);
    for (int frame=0;frame<input.Length;frame++)
        input[frame]=(generator.NextSingle()-0.5f)*0.000044f;
    Reject(() => ReadWeak(), "接近静音");
    Array.Clear(input);
    input[0]=0.0000221f;
    Reject(() => ReadWeak(), "整段录音接近静音");
    input[0]=0.01f;
    Reject(() => ReadWeak(), "仅此探测时段");
    Array.Clear(input);
    for (int frame=0;frame<samples.Length-1097;frame++)
    {
        input[frame+900]+=samples[frame]*0.000175f;
        input[frame+1097]+=second[frame]*0.000175f;
    }
    var result = ReadWeak();
    Console.WriteLine($"Quiet sweep {20*Math.Log10(input.Max(Math.Abs)):F1}dBFS bass={bass} delta={result.DifferenceMs:F5}ms");
    Check(Math.Abs(result.DifferenceMs-197/48d)<(bass?0.08:0.01), "weak, repeatable chirp");
    for(int frame=0;frame<input.Length;frame++) input[frame]*=0.1f;
    Reject(() => ReadWeak(), "接近静音");
}
try
{
    await DelayCalibration.CheckMicrophoneAsync("none", null, new CancellationToken(true));
    throw new Exception("self-test cancel ignored");
}
catch (OperationCanceledException) { checks++; }
try
{
    await DelayCalibration.PreviewAsync("none", false, false, -24, new CancellationToken(true));
    throw new Exception("cancel ignored");
}
catch (OperationCanceledException) { checks++; }
Console.WriteLine($"Synthetic calibration checks passed: {checks}");
int prior = checks;
double NoiseRatio(float[] mono, int rate, bool bass)
{
    var window = new double[rate];
    for (int frame = 0; frame < rate; frame++)
        window[frame] = mono[frame + rate/3] * (1 - Math.Cos(Math.Tau * frame / rate));
    double Energy(int from, int until)
    {
        double energy = 0;
        int count = 0;
        for (int hz = from; hz < until; hz += Math.Max(1,(until-from)/150))
        {
            double multiplier = 2 * Math.Cos(Math.Tau * hz / rate);
            double previous = 0, older = 0;
            foreach (double sample in window)
            {
                double next = sample + multiplier * previous - older;
                older = previous;
                previous = next;
            }
            energy += previous * previous + older * older - multiplier * previous * older;
            count++;
        }
        return energy / count;
    }
    double low = bass ? Energy(45, 65) : Energy(300, 600);
    double high = bass ? Energy(90, 110) : Energy(2400, 2700);
    Check(low > 0 && high > 0, "noise missing band");
    double below = Energy(1, bass ? 25 : 200)/low;
    double above = Energy(bass ? 145 : 3600, 7000)/high;
    Console.WriteLine($"rate={rate} bass={bass} out of band low={below:E3} high={above:E3} ratio={low/high:F3}");
    Check(below < 0.001 && above < 0.001, "noise out of band");
    return low / high;
}
foreach (var kind in Enum.GetValues<TestSound>())
{
    try
    {
        await DelayCalibration.PreviewAsync("none", false, false, -24, new CancellationToken(true), kind);
        throw new Exception("preview ignored cancellation " + kind);
    }
    catch (OperationCanceledException) { checks++; }
}
foreach (bool bass in new[] { false, true })
{
    var signal = new CalibrationSignal(bass);
    int minimumHz = bass ? 40 : 250;
    int maximumHz = bass ? 115 : 3500;
    Reject(() => signal.CreatePreview(48000, 1, false, TestSound.Sine, minimumHz - 1), "超出");
    Reject(() => signal.CreatePreview(48000, 1, false, TestSound.Sine, maximumHz + 1), "超出");
    var before = signal.CreateOutput(48000, 1, false);
    foreach (int rate in new[] { 16000, 44100, 48000, 96000, 192000 })
    {
        int At(int ms) => rate * ms / 1000;
        int Crossings(float[] mono, int start, int duration)
        {
            int count = 0;
            for (int frame = At(start); frame < At(start + duration); frame++)
                if (mono[frame] <= 0 && mono[frame+1] > 0) count++;
            return count;
        }
        foreach (var kind in Enum.GetValues<TestSound>())
        {
            foreach (int channels in new[] { 1, 2 })
            {
                if (kind == TestSound.LeftRight && channels == 1)
                {
                    Reject(() => signal.CreatePreview(rate, channels, false, kind), "一个声道");
                    continue;
                }
                var samples = signal.CreatePreview(rate, channels, false, kind);
                var label = $"{rate}Hz {channels}ch {kind} bass={bass}";
                Check(samples.Length == channels * At(kind == TestSound.Sweep ? signal.PreviewMs : 1950), "duration " + label);
                Check(samples.All(float.IsFinite), "finite " + label);
                Check(Math.Abs(20 * Math.Log10(samples.Max(Math.Abs)) - DelayCalibration.DefaultLevelDb(bass)) < 0.01, "level " + label);
                Check(samples.Take(At(150)*channels).All(value => value == 0) && samples.TakeLast(At(199)*channels).All(value => value == 0), "silence " + label);
                if (kind != TestSound.Sweep)
                    Check(samples.SequenceEqual(signal.CreatePreview(rate, channels, true, kind)), "repeatable " + label);
                if (kind == TestSound.LeftRight)
                {
                    Check(samples.Take(At(800)*2).Where((value,index)=>index%2==1).All(value=>value==0), "isolated left");
                    Check(samples.Skip(At(1100)*2).Where((value,index)=>index%2==0).All(value=>value==0), "isolated right");
                    Check(samples.Skip(At(800)*2).Take(At(300)*2).All(value=>value==0), "stereo gap");
                    Check(samples.Take(At(800)*2).Max(Math.Abs)>0.01 && samples.Skip(At(1100)*2).Max(Math.Abs)>0.01,"both sides audible");
                }
                else if (channels == 2)
                    Check(Enumerable.Range(0, samples.Length/2).All(frame => samples[frame*2]==samples[frame*2+1]), "matched stereo " + label);
            }
        }
        foreach (int? hz in new int?[] { minimumHz, null, bass ? 63 : 1000, maximumHz })
        {
            var tone = signal.CreatePreview(rate, 1, false, TestSound.Sine, hz);
            Check(Math.Abs(Crossings(tone,350,1000) - (hz ?? (bass ? 80 : 440))) <= 1,"pitch");
        }
        var beat = signal.CreatePreview(rate, 1, false, TestSound.Beat);
        for (int index = 0; index < 4; index++)
        {
            Check(Crossings(beat, 160 + 400 * index, 100) >= (bass ? 6 : 87),"beat");
            Check(beat.Skip(At(440 + 400 * index)).Take(At(100)).All(sample=>sample==0),"beat gap");
        }
        var melody = signal.CreatePreview(rate, 1, false, TestSound.Melody);
        int[] pitches = [440,554,659,494,587,440];
        for (int index=0;index<pitches.Length;index++)
            Check(Math.Abs(Crossings(melody,165 + 250*index,200)-pitches[index]*0.2/(bass ? 8 : 1)) < 1.15,"melody pitch");
        double pink = NoiseRatio(signal.CreatePreview(rate,1,false,TestSound.PinkNoise),rate,bass);
        double white = NoiseRatio(signal.CreatePreview(rate,1,false,TestSound.WhiteNoise),rate,bass);
        Console.WriteLine($"Noise low/high power ratio at {rate} Hz bass={bass}: pink {pink:F3}, white {white:F3}");
        Check(white is > 0.65 and < 1.4, "white spectrum");
        Check(pink/white > (bass ? 1.45 : 4.5) && pink/white < (bass ? 2.3 : 7.5), "pink spectrum");
    }
    Check(before.SequenceEqual(signal.CreateOutput(48000,1,false)),"measurement unchanged");
    foreach (int level in new[] { -54, DelayCalibration.MaximumLevelDb(bass) })
        foreach (var kind in Enum.GetValues<TestSound>())
        {
            var preview = new CalibrationSignal(bass,level).CreatePreview(48000,2,false,kind);
            Check(Math.Abs(20 * Math.Log10(preview.Max(Math.Abs)) - level) < 0.01,"level limits");
        }
}
Console.WriteLine($"Preview checks passed: {checks-prior}, total: {checks}");
if (args is ["--export", var destination])
{
    const int rate = 48000;
    void WriteWave(string filename, float[] samples)
    {
        using var writer = new BinaryWriter(File.Create(filename));
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length * sizeof(short));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length * sizeof(short));
        foreach (float sample in samples) writer.Write((short)Math.Round(sample * 32767));
    }
    var sweeps = Path.Combine(destination, "对数扫频");
    Directory.CreateDirectory(sweeps);
    foreach (var (name, low, high) in new[] { ("主音箱",80,16000), ("低音炮",25,200), ("全频",20,20000) })
    {
        var sweep = new SweepSignal(low,high,-36);
        WriteWave(Path.Combine(sweeps, $"{name}-{low}-{high}Hz.wav"),sweep.CreateOutput(rate,2,new AudioDsp.Core.OutputSettings()));
    }
    foreach (bool bass in new[] {false,true})
    {
        var folder = Path.Combine(destination, bass ? "低频" : "普通");
        Directory.CreateDirectory(folder);
        var signal = new CalibrationSignal(bass);
        string[] names = ["校准扫频", bass ? "正弦纯音-80Hz" : "正弦纯音-440Hz", "粉红噪声", "白噪声", "四拍节奏", "短旋律", "先左后右"];
        foreach (var kind in Enum.GetValues<TestSound>())
        {
            var samples = signal.CreatePreview(rate,2,false,kind);
            var filename = Path.Combine(folder, $"{(int)kind+1:00}-{names[(int)kind]}.wav");
            WriteWave(filename,samples);
        }
    }
}
