using AudioDsp.Core;

namespace AudioDsp.Audio;

public sealed record RouteMeasurement(OutputSettings Output, SweepResult Sweep, double ArrivalMs, EndpointLevel Level);
public sealed record EndpointLevel(double Db, double MinimumDb, double StepDb, int Percent, bool Muted);
public sealed record CalibrationChange(RouteMeasurement Measurement, OutputSettings Proposed, double TargetDb)
{
    internal double RequestedDb { get; init; } = TargetDb;
}

public sealed class CalibrationPlan
{
    private const double MaximumAttenuationDb = 18;
    private const double MaximumRoundingErrorDb = 1;
    private readonly CalibrationChange[] changes;
    private readonly Func<string, ICalibrationVolume> open;
    private EndpointLevel[]? applied;
    private int busy;

    private CalibrationPlan(CalibrationChange[] changes, Func<string, ICalibrationVolume> open)
    {
        this.changes = changes;
        this.open = open;
    }

    private static OutputSettings Copy(OutputSettings output) => output with
    {
        Eq = [.. output.Eq],
        GraphicEqDb = [.. output.GraphicEqDb]
    };

    private static RouteMeasurement Copy(RouteMeasurement item) => item with
    {
        Output = Copy(item.Output),
        Sweep = item.Sweep with { Points = [.. item.Sweep.Points], Corrections = [.. item.Sweep.Corrections] }
    };

    public CalibrationChange[] Changes => changes.Select((change, index) => change with
    {
        Measurement = Copy(change.Measurement),
        Proposed = Copy(change.Proposed),
        TargetDb = applied?[index].Db ?? change.TargetDb
    }).ToArray();

    public static EndpointLevel ReadEndpoint(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        using var endpoint = DeviceVolume.OpenCalibration(deviceId);
        return endpoint.ReadLevel();
    }

    public static CalibrationPlan Create(RouteMeasurement[] measurements) =>
        Create(measurements, DeviceVolume.OpenCalibration);

    internal static CalibrationPlan Create(RouteMeasurement[] measurements, Func<string, ICalibrationVolume> open)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        ArgumentNullException.ThrowIfNull(open);
        if (measurements.Length == 0 || measurements.Any(item => item is not
            { Output: not null, Sweep: { Points: not null, Corrections: not null }, Level: not null }))
            throw new ArgumentException("缺少输出、扫频或设备音量测量结果。", nameof(measurements));

        var outputs = measurements.Select(item => item.Output).ToArray();
        Routing.Validate(new EngineSettings { Outputs = outputs });
        if (outputs.Any(output => string.IsNullOrWhiteSpace(output.DeviceId)) ||
            outputs.DistinctBy(output => output.DeviceId, AudioDevices.IdComparer).Count() != outputs.Length)
            throw new ArgumentException("每路校准必须使用独立的播放设备。", nameof(measurements));

        var routes = measurements.Select(Copy).ToArray();
        var levels = routes.Select(EffectiveLevel).ToArray();
        double quietest = levels.Min();
        double latest = routes.Max(item => item.ArrivalMs);
        var changes = new CalibrationChange[routes.Length];
        for (int index = 0; index < routes.Length; index++)
        {
            var item = routes[index];
            double delay = latest - item.ArrivalMs;
            if (delay > 2000)
                throw new InvalidOperationException($"「{item.Output.Name}」需要补偿 {delay:F2} ms，超过 2000 ms 上限。");
            var proposed = Copy(item.Output) with
            {
                DelayMs = routes.Length == 1 ? item.Output.DelayMs : Math.Round(delay, 2)
            };
            int next = 0;
            foreach (var cut in item.Sweep.Corrections)
            {
                if (cut is not { Enabled: true, GainDb: >= -6 and < 0 })
                    throw new InvalidOperationException($"「{item.Output.Name}」的校正 EQ 必须为已启用的削峰段，每段最多 6 dB。");
                while (next < proposed.Eq.Length && proposed.Eq[next].Enabled) next++;
                if (next == proposed.Eq.Length)
                    throw new InvalidOperationException($"「{item.Output.Name}」的空闲 EQ 段不足，请重新测量。");
                proposed.Eq[next++] = cut;
            }
            double attenuation = levels[index] - quietest;
            changes[index] = new CalibrationChange(item, proposed, Target(item, attenuation))
            {
                RequestedDb = item.Level.Db - attenuation
            };
        }
        Routing.Validate(new EngineSettings { Outputs = changes.Select(change => change.Proposed).ToArray() });
        return new CalibrationPlan(changes, open);
    }

    private static double EffectiveLevel(RouteMeasurement item)
    {
        var (output, sweep, arrival, level) = item;
        if (!double.IsFinite(arrival) || !double.IsFinite(sweep.LevelDb) ||
            !double.IsFinite(sweep.SignalToNoiseDb) || sweep.SignalToNoiseDb < 10)
            throw new InvalidOperationException($"「{output.Name}」的到达时间、扫频电平或信噪比无效，请重新测量。");
        if (level.Muted || level.Percent is <= 0 or > 100 || !double.IsFinite(level.Db) ||
            !double.IsFinite(level.MinimumDb) || level.Db <= level.MinimumDb ||
            !double.IsFinite(level.StepDb) || level.StepDb <= 0)
            throw new InvalidOperationException($"「{output.Name}」的 Windows 设备已静音、音量为零或 dB 范围无效。");

        var valid = sweep.Points.Where(point => point is { Frequency: >= 20 and <= 20000 } &&
            (!output.HighPass.Enabled || point.Frequency >= output.HighPass.Frequency) &&
            (!output.LowPass.Enabled || point.Frequency <= output.LowPass.Frequency) &&
            double.IsFinite(point.MeasuredDb) && double.IsFinite(point.PredictedDb)).ToArray();
        if (valid.Length == 0)
            throw new InvalidOperationException($"「{output.Name}」在分频通带内没有有效扫频点。");

        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }

        double eqShift = Median(valid.Select(point => point.PredictedDb)) - Median(valid.Select(point => point.MeasuredDb));
        double result = sweep.LevelDb + output.GainDb + eqShift;
        if (!double.IsFinite(result))
            throw new InvalidOperationException($"「{output.Name}」校正后的电平无效。");
        return result;
    }

    private static double Target(RouteMeasurement item, double attenuation)
    {
        var level = item.Level;
        if (attenuation == 0) return level.Db;
        double requested = level.Db - attenuation;
        double steps = Math.Round((requested - level.MinimumDb) / level.StepDb);
        double target = level.MinimumDb + steps * level.StepDb;
        if (Math.Abs(target - requested) >= attenuation) target = level.Db;
        if (attenuation > MaximumAttenuationDb || level.Db - target > MaximumAttenuationDb)
            throw new InvalidOperationException($"「{item.Output.Name}」需衰减 {attenuation:F2} dB，自动衰减上限为 {MaximumAttenuationDb} dB，请先手动平衡音量。");
        if (requested <= level.MinimumDb || target <= level.MinimumDb)
            throw new InvalidOperationException($"「{item.Output.Name}」衰减后将达到或低于设备下限 {level.MinimumDb:F2} dB，请先手动平衡音量。");
        if (!double.IsFinite(target) || target > level.Db || Math.Abs(target - requested) > MaximumRoundingErrorDb)
            throw new InvalidOperationException($"「{item.Output.Name}」的音量步进为 {level.StepDb:F2} dB，无法在 {MaximumRoundingErrorDb} dB 误差内匹配。");
        return target;
    }

    public void Apply(Action<OutputSettings[]> commit) => Execute(commit, restore: false);

    public void Restore(Action<OutputSettings[]> commit) => Execute(commit, restore: true);

    private OutputSettings[] Settings(bool original) =>
        changes.Select(change => Copy(original ? change.Measurement.Output : change.Proposed)).ToArray();

    private void Execute(Action<OutputSettings[]> commit, bool restore)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (Interlocked.Exchange(ref busy, 1) != 0)
            throw new InvalidOperationException("正在应用或还原校准，请勿重复操作。");
        var endpoints = new List<Endpoint>();
        try
        {
            if (restore != (applied != null))
                throw new InvalidOperationException(restore ? "尚未应用此校准计划。" : "此校准计划已应用。");
            for (int index = 0; index < changes.Length; index++)
            {
                var change = changes[index];
                var device = open(change.Measurement.Output.DeviceId);
                endpoints.Add(new Endpoint(device, change, applied?[index]));
            }
            foreach (var endpoint in endpoints) endpoint.Verify();
            bool commitStarted = false;
            try
            {
                foreach (var endpoint in endpoints) endpoint.Write();
                foreach (var endpoint in endpoints) endpoint.Verify();
                commitStarted = true;
                commit(Settings(restore));
                foreach (var endpoint in endpoints) endpoint.Verify();
                applied = restore ? null : endpoints.Select(endpoint => endpoint.Expected).ToArray();
            }
            catch (Exception failure)
            {
                var errors = new List<Exception>();
                if (commitStarted)
                {
                    try { commit(Settings(!restore)); }
                    catch (Exception error) { errors.Add(error); }
                }
                for (int index = endpoints.Count - 1; index >= 0; index--)
                {
                    try { endpoints[index].Rollback(); }
                    catch (Exception error) { errors.Add(error); }
                }
                if (errors.Count == 0) throw;
                throw new AggregateException("校准操作失败，部分设置未能回滚，请核对 Windows 音量和通道设置。", [failure, .. errors]);
            }
        }
        finally
        {
            try { foreach (var endpoint in endpoints) endpoint.Dispose(); }
            finally { Volatile.Write(ref busy, 0); }
        }
    }

    private sealed class Endpoint(ICalibrationVolume device, CalibrationChange change, EndpointLevel? appliedLevel) : IDisposable
    {
        private readonly EndpointLevel before = appliedLevel ?? change.Measurement.Level;
        private readonly double target = appliedLevel == null ? change.TargetDb : change.Measurement.Level.Db;
        private bool attempted;

        public EndpointLevel Expected { get; private set; } = appliedLevel ?? change.Measurement.Level;

        public void Verify()
        {
            if (device.ReadLevel() != Expected)
                throw new InvalidOperationException($"「{change.Proposed.Name}」的 Windows 音量、静音或设备范围已变化，已停止操作。");
        }

        private bool AtTarget(EndpointLevel actual) => actual.Muted == before.Muted &&
            actual.MinimumDb == before.MinimumDb && actual.StepDb == before.StepDb &&
            Math.Abs(actual.Db - target) <= Math.Min(MaximumRoundingErrorDb, before.StepDb * 0.5 + 0.001);

        public void Write()
        {
            if (before.Db == target) return;
            Verify();
            attempted = true;
            device.SetDb(target);
            var actual = device.ReadLevel();
            if (!AtTarget(actual) || actual.Percent is <= 0 or > 100 ||
                (appliedLevel == null ? actual.Db >= before.Db || before.Db - actual.Db > MaximumAttenuationDb ||
                    Math.Abs(actual.Db - change.RequestedDb) > MaximumRoundingErrorDb : actual != change.Measurement.Level))
                throw new InvalidOperationException($"「{change.Proposed.Name}」的 Windows 音量读回不符，目标 {target:F2} dB，实际 {actual.Db:F2} dB。");
            Expected = actual;
        }

        public void Rollback()
        {
            if (!attempted) return;
            var current = device.ReadLevel();
            if (current == before) return;
            if (Expected == before ? !AtTarget(current) : current != Expected)
                throw new InvalidOperationException($"「{change.Proposed.Name}」的音量或静音已变化，未覆盖该设备。");
            device.SetDb(before.Db);
            if (device.ReadLevel() != before)
                throw new InvalidOperationException($"「{change.Proposed.Name}」的音量回滚后读回不符。");
        }

        public void Dispose() => device.Dispose();
    }
}
