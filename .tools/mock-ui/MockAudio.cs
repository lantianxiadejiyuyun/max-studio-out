using AudioDsp.Core;
using AudioDsp.Audio;

namespace AudioDsp.Desktop;

internal static class InputNoiseCapture
{
    public static bool Fail { get; set; }
    public static bool WaitForStop { get; set; }
    public static Task<NoiseProfile> LearnAsync(string id, bool loopback, IProgress<double> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Fail) throw new InvalidOperationException("模拟数字静音");
        if (WaitForStop)
        {
            var pending = new TaskCompletionSource<NoiseProfile>();
            token.Register(() => pending.TrySetCanceled(token));
            return pending.Task;
        }
        progress.Report(1);
        return Task.FromResult(new NoiseProfile(id, loopback, 48000, -63.2, Enumerable.Repeat(1e-9, 513).ToArray()));
    }
}

internal sealed class CalibrationPlan(CalibrationChange[] changes)
{
    internal CalibrationChange[] Changes => changes;
    internal void Apply(Action<OutputSettings[]> commit) => commit(changes.Select(item => item.Proposed).ToArray());
    internal void Restore(Action<OutputSettings[]> commit) => commit(changes.Select(item => item.Measurement.Output).ToArray());
}

internal static class DelayCalibration
{
    public static bool SimulateFailure { get; set; }
    public static Task<CalibrationPlan> CalibrateAllAsync(OutputSettings[] outputs, string? mic, IRemoteMicrophone? phone,
        int db, IProgress<CalibrationStep> progress, IProgress<float> peaks, CancellationToken token, bool filterAmbient)
    {
        if (SimulateFailure) throw new InvalidOperationException("模拟断开");
        var measured = outputs.Select((output, index) =>
        {
            var cuts = new[] { new EqBand(true, 190 + index * 250, -3.2, 1.7) };
            var sweep = new SweepResult([new(125, -2, -2), new(500, 0, 0), new(1000, 1, 1)], cuts, 31.8 + index * 2.5)
            { LevelDb = -18 - index * 3.5, AmbientDb = filterAmbient ? -62.8 : null };
            return new RouteMeasurement(output, sweep, index * 7.25, new EndpointLevel(-8, -64, 0.25, 78, false));
        }).ToArray();
        var plan = AudioDsp.Audio.CalibrationPlan.Create(measured);
        return Task.FromResult(new CalibrationPlan(plan.Changes));
    }
    public static List<(string Id, TestSound Sound, int? Hz)> Plays { get; } = [];
    public static string? LastSweepId { get; private set; }
    public const int MinimumLevelDb = -54;
    public static int SweepLimitHz(int rate) => AudioDsp.Audio.DelayCalibration.SweepLimitHz(rate);
    public static int DefaultLevelDb(bool bass) => AudioDsp.Audio.DelayCalibration.DefaultLevelDb(bass);
    public static int MaximumLevelDb(bool bass) => AudioDsp.Audio.DelayCalibration.MaximumLevelDb(bass);
    public static Task PreviewAsync(string id, bool second, bool bass, int db, CancellationToken token, TestSound kind, int? hz)
    {
        token.ThrowIfCancellationRequested();
        Plays.Add((id,kind,hz));
        return Task.CompletedTask;
    }
    public static Task PreviewSweepAsync(OutputSettings output, int low, int high, int db, CancellationToken token,
        AudioDsp.Audio.SweepChannel channel = AudioDsp.Audio.SweepChannel.Stereo)
    {
        LastSweepId = output.DeviceId;
        return Task.CompletedTask;
    }
    public static Task<MicrophoneCheckResult> CheckMicrophoneAsync(string id, IProgress<float> meter, CancellationToken token) =>
        throw new InvalidOperationException("No physical capture");
    public static Task<MicrophoneCheckResult> CheckMicrophoneAsync(IRemoteMicrophone phone, IProgress<float> meter, CancellationToken token) =>
        Task.FromResult(new MicrophoneCheckResult(0.23f, true, "手机测试通过"));
    public static Task<CalibrationResult> MeasureAsync(string mic, string first,string second,IProgress<string> progress,CancellationToken token,bool bass,int db,IProgress<float> levels) =>
        throw new InvalidOperationException("No physical capture");
    public static Task<CalibrationResult> MeasureAsync(IRemoteMicrophone phone, string first, string second,
        IProgress<string> progress, CancellationToken token, bool bass, int db, IProgress<float> levels) =>
        Task.FromResult(new CalibrationResult(6.5, 0.97, "手机测量成功"));
    public static Task<SweepResult> MeasureSweepAsync(IRemoteMicrophone phone, OutputSettings output, int low, int high, int db,
        IProgress<string> progress, IProgress<float> meter, CancellationToken token, bool filterAmbient,
        AudioDsp.Audio.SweepChannel channel = AudioDsp.Audio.SweepChannel.Stereo) =>
        MeasureSweepAsync("phone", output, low, high, db, progress, meter, token, filterAmbient, channel);
    public static Task<SweepResult> MeasureSweepAsync(string mic, OutputSettings output, int low, int high, int db,
        IProgress<string> progress, IProgress<float> meter, CancellationToken token, bool filterAmbient,
        AudioDsp.Audio.SweepChannel channel = AudioDsp.Audio.SweepChannel.Stereo)
    {
        var type = typeof(SweepResult).Assembly.GetType("AudioDsp.Audio.SweepSignal")!;
        var privateMember = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var sweep = Activator.CreateInstance(type, privateMember, null, [low,high,db],null)!;
        var room = new OutputSettings();
        room.Eq[0] = new EqBand(true, 240, 7, 2.5);
        room.Eq[1] = new EqBand(true, 1100, -3, 3);
        room.Eq[2] = new EqBand(true, 2400, 5, 1.5);
        var samples = (float[])type.GetMethod("CreateOutput",privateMember)!.Invoke(sweep,
            [48000,1,room,AudioDsp.Audio.SweepChannel.Stereo])!;
        var measured = (SweepResult)type.GetMethod("Analyze",privateMember)!.Invoke(sweep,[samples,48000,48000,output,token,null])!;
        return Task.FromResult(measured with { AmbientDb = filterAmbient ? -64.7 : null });
    }
}
