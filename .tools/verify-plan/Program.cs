using AudioDsp.Audio;
using AudioDsp.Core;

int passed = 0;
void Run(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine($"PASS {name}");
}

static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("Assertion failed.");
}

static void Near(double actual, double expected)
{
    if (!(Math.Abs(actual - expected) < 0.00001))
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}

static T Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T exception) { return exception; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static RouteMeasurement Route(string id, double level, double arrival = 0) => new(
    new OutputSettings { Id = id, DeviceId = id, Name = id, DelayMs = 11.125 },
    new SweepResult([new(1000, 0, 0)], [], 40) { LevelDb = level },
    arrival, new EndpointLevel(-10, -60, 0.25, 67, false));

static void Ignore(OutputSettings[] settings) { }

var quiet = Route("quiet", -20);
var loud = Route("loud", -12, -4);
var third = Route("third", -17, 2);
var cut = new EqBand(true, 1000, -4, 2);

Run("independent passbands, paired medians, existing gain, sparse EQ slots, relative arrival", () =>
{
    var bass = quiet with
    {
        Output = quiet.Output with { LowPass = new(true, 100, 24, FilterType.LinkwitzRiley), GainDb = -3 },
        Sweep = quiet.Sweep with { Points = [new(40, 0, 0), new(80, 0, 0)] },
        Level = new EndpointLevel(-31, -60, 0.5, 9, false),
        ArrivalMs = 15
    };
    var main = loud with
    {
        Output = loud.Output with
        {
            GainDb = -4, Invert = true, Solo = true, Muted = true, Channel = ChannelMode.Left,
            HighPass = new(true, 150, 24, FilterType.LinkwitzRiley),
            LowPass = new(true, 6000, 24, FilterType.LinkwitzRiley),
            Eq = OutputSettings.DefaultEq()
        },
        Sweep = loud.Sweep with
        {
            Points = [new(70, 0, -45), new(100, 0, -40), new(150, -4, -4), new(500, 0, 0),
                new(1000, 0, -4), new(6000, 5, 4), new(7000, 0, -40), new(8000, 0, -40),
                new(1300, double.NaN, -10), new(2000, 0, double.NaN)],
            Corrections = [cut, new(true, 3000, -1, 1)]
        },
        ArrivalMs = -1.234
    };
    main.Output.Eq[0] = new(true, 450, 6, 1);
    main.Output.Eq[2] = new(true, 1200, -3, 1);
    var changes = CalibrationPlan.Create([main, bass]).Changes;
    var proposed = changes[0].Proposed;
    Near(changes[0].TargetDb, -15);
    Near(changes[1].TargetDb, -31);
    Near(proposed.DelayMs, 16.23);
    Near(changes[1].Proposed.DelayMs, 0);
    Check(proposed.GraphicEqDb.SequenceEqual(main.Output.GraphicEqDb));
    Check((proposed with { Eq = main.Output.Eq, GraphicEqDb = main.Output.GraphicEqDb, DelayMs = main.Output.DelayMs }) == main.Output);
    Check(proposed.Eq.SequenceEqual([main.Output.Eq[0], cut, main.Output.Eq[2], main.Sweep.Corrections[1],
        main.Output.Eq[4], main.Output.Eq[5]]));
    Check(!main.Output.Eq[1].Enabled && !main.Output.Eq[3].Enabled);
});

Run("real offline sweep analysis with different stimulus levels", () =>
{
    static RouteMeasurement Measure(RouteMeasurement route, int stimulus, double transfer)
    {
        var signal = new SweepSignal(80, 8000, stimulus);
        var samples = signal.CreateOutput(48000, 1, route.Output);
        for (int index = 0; index < samples.Length; index++) samples[index] *= (float)transfer;
        var sweep = signal.Analyze(samples, 48000, 48000, route.Output, default);
        return route with { Sweep = sweep };
    }
    var first = Measure(loud with { Output = loud.Output with { GainDb = -2 } }, -36, 1);
    var second = Measure(quiet, -24, 0.5);
    var changes = CalibrationPlan.Create([first, second]).Changes;
    Near(changes[0].TargetDb, -14);
    Near(changes[1].TargetDb, -10);
});

Run("remeasured transfer after applying actual DSP peak corrections", () =>
{
    static SweepResult Measure(OutputSettings output, double attenuationDb)
    {
        var signal = new SweepSignal(300, 3000, -36);
        var samples = signal.CreateOutput(48000, 1, output);
        float scale = (float)Math.Pow(10, -attenuationDb / 20);
        for (int index = 0; index < samples.Length; index++) samples[index] *= scale;
        return signal.Analyze(samples, 48000, 48000, output, default);
    }

    var peaked = loud.Output with { GainDb = -2, Eq = OutputSettings.DefaultEq() };
    peaked.Eq[2] = new(true, 1000, 9, 2);
    var reference = Measure(quiet.Output, 6);
    var measured = Measure(peaked, 0);
    Check(measured.Corrections.Length > 0);
    var plan = CalibrationPlan.Create([loud with { Output = peaked, Sweep = measured }, quiet with { Sweep = reference }]);
    var change = plan.Changes[0];
    var after = Measure(change.Proposed, loud.Level.Db - change.TargetDb);
    double residual = after.LevelDb + change.Proposed.GainDb - reference.LevelDb;
    Console.WriteLine($"  {measured.Corrections.Length} cuts, residual {residual:F3} dB");
    Check(Math.Abs(residual) <= 0.25 && change.Proposed.Eq[2] == peaked.Eq[2]);
});

Run("no gain from percent, minimum-anchored quantization, sub-step changes", () =>
{
    var coarse = loud with { Level = new(-10, -60.25, 0.5, 1, false) };
    var changes = CalibrationPlan.Create([quiet, coarse with { Sweep = loud.Sweep with { LevelDb = -18.8 } }]).Changes;
    Near(changes[1].TargetDb, -11.25);
    var tied = CalibrationPlan.Create([quiet, coarse with { Sweep = quiet.Sweep }]).Changes;
    Near(tied[1].TargetDb, -10);
    var near = CalibrationPlan.Create([quiet, Route("near", -19.95)]).Changes;
    Near(near[1].TargetDb, -10);
});

Run("single route preserves delay, snapshots resist caller mutation, no volume writes", () =>
{
    var original = Route("single", -21);
    var route = original with { Sweep = original.Sweep with { Corrections = [cut] } };
    var fake = new FakeVolume(route.Level);
    route.Output.GraphicEqDb[10] = -2.3;
    var plan = CalibrationPlan.Create([route], _ => fake);
    route.Output.Eq[1] = cut;
    route.Output.GraphicEqDb[10] = 6;
    route.Sweep.Corrections[0] = cut with { GainDb = -1 };
    var preview = plan.Changes;
    preview[0].Proposed.Eq[0] = cut with { GainDb = 5 };
    preview[0].Measurement.Output.Eq[3] = cut;
    preview[0].Proposed.GraphicEqDb[10] = 3;
    preview[0].Measurement.Output.GraphicEqDb[10] = -7;
    preview[0] = preview[0] with { TargetDb = 0 };
    plan.Apply(settings =>
    {
        Near(settings[0].DelayMs, 11.125);
        Check(settings[0].Eq[0] == cut && !settings[0].Eq[1].Enabled);
        Near(settings[0].GraphicEqDb[10], -2.3);
        settings[0].GraphicEqDb[10] = 1;
        settings[0].Eq[4] = cut;
    });
    plan.Restore(settings =>
    {
        Check(settings[0].Eq.SequenceEqual(OutputSettings.DefaultEq()));
        Near(settings[0].GraphicEqDb[10], -2.3);
    });
    Check(fake.Writes.Count == 0 && fake.Disposals == 2 && plan.Changes[0].Measurement.Sweep.Corrections[0] == cut);
});

Run("bounds for attenuation, range, quantization and delay", () =>
{
    Near(CalibrationPlan.Create([quiet, Route("limit", -2, 2000)]).Changes[1].TargetDb, -28);
    Throws<InvalidOperationException>(() => CalibrationPlan.Create([quiet, Route("excess", -1)]));
    Throws<InvalidOperationException>(() => CalibrationPlan.Create([quiet, Route("late", -17, 2000.001)]));
    Throws<InvalidOperationException>(() => CalibrationPlan.Create([quiet, loud with { Level = loud.Level with { MinimumDb = -18 } }]));
    Throws<InvalidOperationException>(() => CalibrationPlan.Create([quiet, third with { Level = third.Level with { StepDb = 5 } }]));
});

Run("reject bad measurements, empty passbands, duplicate endpoints and unsafe EQ", () =>
{
    Throws<ArgumentException>(() => CalibrationPlan.Create([]));
    Throws<ArgumentException>(() => CalibrationPlan.Create([quiet, loud with { Output = loud.Output with { DeviceId = "QUIET" } }]));
    Throws<InvalidDataException>(() => CalibrationPlan.Create([quiet, loud with { Output = loud.Output with { Id = quiet.Output.Id } }]));
    foreach (var invalid in new[]
    {
        loud with { ArrivalMs = double.NaN }, Route("bad", double.NaN),
        loud with { Level = loud.Level with { Muted = true } },
        loud with { Level = loud.Level with { Percent = 0 } },
        loud with { Level = loud.Level with { StepDb = 0 } },
        loud with { Level = loud.Level with { Db = double.NaN } },
        loud with { Sweep = loud.Sweep with { SignalToNoiseDb = 9 } },
        loud with { Sweep = loud.Sweep with { Points = [new(100, double.NaN, double.NaN)] } },
        loud with { Output = loud.Output with { HighPass = new(true, 1500, 24, FilterType.LinkwitzRiley) } },
        loud with { Sweep = loud.Sweep with { Corrections = [cut with { GainDb = 2 }] } },
        loud with { Sweep = loud.Sweep with { Corrections = [cut with { GainDb = -7 }] } },
        loud with { Sweep = loud.Sweep with { Corrections = [cut] }, Output = loud.Output with { Eq = Enumerable.Repeat(cut, 6).ToArray() } }
    })
        Throws<InvalidOperationException>(() => CalibrationPlan.Create([quiet, invalid]));
});

(CalibrationPlan Plan, FakeVolume First, FakeVolume Second, FakeVolume Reference) Setup()
{
    var first = new FakeVolume(loud.Level);
    var second = new FakeVolume(third.Level);
    var reference = new FakeVolume(quiet.Level);
    var plan = CalibrationPlan.Create([loud, third, quiet], id => id switch
    {
        "loud" => first, "third" => second, "quiet" => reference, _ => throw new ArgumentException(id)
    });
    return (plan, first, second, reference);
}

Run("apply, restore, reapply and reject invalid state transitions or reentry", () =>
{
    var (plan, first, second, reference) = Setup();
    Throws<InvalidOperationException>(() => plan.Restore(Ignore));
    plan.Apply(settings =>
    {
        Check(settings.Select(output => output.DelayMs).SequenceEqual([6d, 0, 2]));
        Throws<InvalidOperationException>(() => plan.Apply(Ignore));
    });
    Throws<InvalidOperationException>(() => plan.Apply(Ignore));
    Check(first.Writes.SequenceEqual([-18d]) && second.Writes.SequenceEqual([-13d]));
    plan.Restore(settings => Check(settings.All(output => output.DelayMs == 11.125)));
    Check(first.Current == loud.Level && second.Current == third.Level);
    plan.Apply(Ignore);
    plan.Restore(Ignore);
    Check(reference.Writes.Count == 0 && reference.Disposals == 4);
});

foreach (bool restoring in new[] { false, true })
{
    string operation = restoring ? "restore" : "apply";
    Run($"{operation} preflight rejects external dB, percent, mute and range changes before any write", () =>
    {
        foreach (var changed in new[]
        {
            quiet.Level with { Db = -10.01 }, quiet.Level with { Percent = 66 }, quiet.Level with { Muted = true },
            quiet.Level with { StepDb = 0.5 }, quiet.Level with { MinimumDb = -65 }
        })
        {
            var (plan, first, second, reference) = Setup();
            if (restoring) plan.Apply(Ignore);
            reference.Current = changed;
            int calls = 0;
            Action<Action<OutputSettings[]>> execute = restoring ? plan.Restore : plan.Apply;
            Throws<InvalidOperationException>(() => execute(_ => calls++));
            Check(first.Writes.Count == (restoring ? 1 : 0) && second.Writes.Count == first.Writes.Count);
            Check(reference.Current == changed && calls == 0);
        }
    });

    Run($"{operation} rolls back earlier writes and a write that threw after taking effect", () =>
    {
        var (plan, first, second, _) = Setup();
        if (restoring) plan.Apply(Ignore);
        var initial = (first.Current, second.Current);
        Action<Action<OutputSettings[]>> execute = restoring ? plan.Restore : plan.Apply;
        second.AfterWrite = () => throw new IOException("write failed after change");
        int calls = 0;
        Throws<IOException>(() => execute(_ => calls++));
        Check(calls == 0 && initial == (first.Current, second.Current));
        execute(Ignore);
    });

    Run($"{operation} compensates partially committed software and restores endpoint snapshots", () =>
    {
        var (plan, first, second, _) = Setup();
        if (restoring) plan.Apply(Ignore);
        var initial = (first.Current, second.Current);
        int calls = 0;
        double delay = 0;
        Action<Action<OutputSettings[]>> execute = restoring ? plan.Restore : plan.Apply;
        Throws<IOException>(() => execute(settings =>
        {
            delay = settings[0].DelayMs;
            if (++calls == 1) throw new IOException("commit failed after partial update");
        }));
        Near(delay, restoring ? 6 : 11.125);
        Check(calls == 2 && initial == (first.Current, second.Current));
        execute(Ignore);
    });
}

Run("opening a later endpoint fails without a write and closes earlier handles", () =>
{
    var first = new FakeVolume(loud.Level);
    var plan = CalibrationPlan.Create([loud, quiet], id => id == "loud" ? first : throw new IOException("offline"));
    Throws<IOException>(() => plan.Apply(Ignore));
    Check(first.Disposals == 1 && first.Writes.Count == 0);
});

Run("restore compares actual applied percent and dB, including changes within a hardware step", () =>
{
    var (plan, first, second, _) = Setup();
    plan.Apply(Ignore);
    var saved = second.Current;
    second.Current = saved with { Percent = saved.Percent + 1 };
    Throws<InvalidOperationException>(() => plan.Restore(Ignore));
    second.Current = saved with { Db = saved.Db - 0.01 };
    Throws<InvalidOperationException>(() => plan.Restore(Ignore));
    Check(first.Writes.Count == 1 && second.Writes.Count == 1);
    second.Current = saved;
    plan.Restore(Ignore);
});

Run("restore uses actual readback within floating-point tolerance", () =>
{
    var (plan, first, _, _) = Setup();
    first.AfterWrite = () => first.Current = first.Current with { Db = -18.0002 };
    plan.Apply(Ignore);
    plan.Restore(Ignore);
    Check(first.Current == loud.Level);
});

Run("external change between writes is preserved while earlier write is reversed", () =>
{
    var (plan, first, second, _) = Setup();
    first.AfterWrite = () => second.Current = second.Current with { Db = -34 };
    Throws<InvalidOperationException>(() => plan.Apply(Ignore));
    Check(first.Current == loud.Level && second.Writes.Count == 0 && second.Current.Db == -34);
});

Run("readback failure after write and ignored write roll back without a commit", () =>
{
    foreach (bool ignored in new[] { true, false })
    {
        var (plan, first, second, _) = Setup();
        second.AfterWrite = () =>
        {
            if (ignored) second.Current = third.Level;
            else second.FailNextRead = true;
        };
        int calls = 0;
        if (ignored) Throws<InvalidOperationException>(() => plan.Apply(_ => calls++));
        else Throws<IOException>(() => plan.Apply(_ => calls++));
        Check(first.Current == loud.Level && second.Current == third.Level && calls == 0);
    }
});

Run("post-commit verification and rollback never overwrite an external mute or new level", () =>
{
    foreach (bool mute in new[] { true, false })
    {
        var (plan, first, second, _) = Setup();
        int calls = 0;
        var external = mute ? third.Level with { Db = -13, Muted = true } : third.Level with { Db = -25 };
        var error = Throws<AggregateException>(() => plan.Apply(_ =>
        {
            if (++calls == 1) second.Current = external;
        }));
        Check(error.InnerExceptions.Count == 2 && calls == 2 && second.Current == external && second.Writes.Count == 1);
        Check(first.Current == loud.Level);
    }
});

Run("report primary, callback and rollback failures, continue restoring remaining endpoints", () =>
{
    var (plan, first, second, _) = Setup();
    second.AfterWrite = () => second.AfterWrite = () => second.Current = second.Current with { Db = -13 };
    var failure = Throws<AggregateException>(() => plan.Apply(_ => throw new IOException("commit")));
    Check(failure.InnerExceptions.Count == 3 && first.Current == loud.Level && second.Current.Db == -13);
    Check(first.Disposals == 1 && second.Disposals == 1);
});

Run("USB driver returning off-grid dB levels keeps actual readback and restores exactly", () =>
{
    var device = loud with { Level = new(-0.94140625, -28.375, 0.1875, 100, false) };
    var hardware = new FakeVolume(device.Level);
    var reference = new FakeVolume(quiet.Level);
    var plan = CalibrationPlan.Create([device, quiet], id => id == "loud" ? hardware : reference);
    var expected = plan.Changes[0].TargetDb;
    hardware.AfterWrite = () => hardware.Current = hardware.Current with { Db = expected + 0.057 };
    plan.Apply(Ignore);
    Near(plan.Changes[0].TargetDb, expected + 0.057);
    plan.Restore(Ignore);
    Check(hardware.Current == device.Level);
});

Run("automatic passband selection for 110 Hz low pass and full range at different rates", () =>
{
    var bass = quiet.Output with { LowPass = new(true, 110, 24, FilterType.LinkwitzRiley) };
    Check(DelayCalibration.SweepRange(bass, 48000) == (25, 110));
    Check(DelayCalibration.SweepRange(loud.Output, 48000) == (80, 16000));
    Check(DelayCalibration.SweepRange(loud.Output, 16000) == (80, 7360));
    Throws<InvalidOperationException>(() => DelayCalibration.SweepRange(bass with
        { HighPass = new(true, 80, 24, FilterType.LinkwitzRiley) }, 48000));
});

Console.WriteLine($"Offline calibration plan checks passed: {passed}");

internal sealed class FakeVolume(EndpointLevel original) : ICalibrationVolume
{
    private readonly EndpointLevel initial = original;
    public EndpointLevel Current { get; set; } = original;
    public List<double> Writes { get; } = [];
    public Action? AfterWrite { get; set; }
    public bool FailNextRead { get; set; }
    public int Disposals { get; private set; }

    public EndpointLevel ReadLevel()
    {
        if (!FailNextRead) return Current;
        FailNextRead = false;
        throw new IOException("readback unavailable");
    }

    public void SetDb(double db)
    {
        Writes.Add(db);
        Current = Current with { Db = db, Percent = db == initial.Db ? initial.Percent : 21 };
        var callback = AfterWrite;
        AfterWrite = null;
        callback?.Invoke();
    }

    public void Dispose() => Disposals++;
}
