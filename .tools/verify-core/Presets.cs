using System.Text.Json;
using AudioDsp.Core;

internal static partial class Program
{
    private static void WindowsVolume()
    {
        var cable = new DeviceInfo("capture", "CABLE Output (VB-Audio Virtual Cable)", true, Rate, 2, false, false, "root-a");
        var play = cable with { Name = "CABLE Input (VB-Audio Virtual Cable)", Id = "play", IsInput = false };
        var multi = play with { Name = "CABLE In 16ch (VB-Audio Virtual Cable)", Id = "multi" };
        var unrelated = play with { Id = "other", IsDefault = true, ControllerId = "root-b" };
        var mic = new DeviceInfo("mic", "microphone", true, Rate, 1, true);
        var physical = new DeviceInfo("speaker", "line out", false, Rate, 2, false);
        DeviceInfo[] list = [unrelated, multi, cable, play, mic, physical];
        var setup = Setup with { InputId = cable.Id, MasterDb = -43 };
        Check(Routing.VolumeSources(setup, list).SequenceEqual([play, multi, cable]), "matched playback and capture");
        Check(Routing.VolumeSources(setup, [cable, play, multi with { IsDefault = true }])[0].Id == multi.Id,
            "prefer keyboard target");
        Check(Routing.VolumeSources(setup, [cable, unrelated, mic, physical]).SequenceEqual([cable]), "avoid wrong cable");
        Check(Routing.VolumeSources(setup with { InputId = mic.Id }, list).SequenceEqual([mic]), "microphone");
        Check(Routing.VolumeSources(setup with { InputId = physical.Id, Loopback = true }, list).SequenceEqual([physical]),
            "loopback");
        Check(Routing.VolumeSources(setup, []).Length == 0, "offline");
        var follow = setup with { VolumeMode = VolumeMode.Follow, VolumeSourceId = play.Id };
        var level = new SourceVolume(play.Id, 54, false, -8.3);
        Check(Routing.Master(setup, level) == new MasterLevel(-43, false), "off");
        Check(Routing.Master(follow, level) == new MasterLevel(-51.3, false), "dB change");
        Check(Routing.Master(follow, level with { Percent = 100, RelativeDb = 0 }).Db == -43, "unity maximum");
        Check(Routing.Master(follow, level with { RelativeDb = 5 }).Db == -43, "never exceed cap");
        Check(Routing.Master(follow, level with { Percent = 2, RelativeDb = -54 }).Db == -97, "quiet range");
        Check(Routing.Master(follow with { Muted = true }, level).Gain == 0, "manual mute independent");
        var muteOnly = follow with { VolumeMode = VolumeMode.MuteOnly };
        Check(Routing.Master(muteOnly, level).Db == -43, "avoid double attenuation");
        foreach (var missing in new SourceVolume?[]
        {
            null, level with { Percent = 0 }, level with { Muted = true }, level with { DeviceId = "other" },
            level with { Percent = 104 }, level with { RelativeDb = double.NaN }
        })
        {
            Check(Routing.Master(follow, missing).Gain == 0, "safe mute");
            Check(Routing.Master(muteOnly, missing).Gain == 0, "safe mute-only");
            Check(Routing.Master(setup, missing).Gain > 0, "manual unaffected");
        }
        Check(Routing.Master(follow, level).Gain > 0 && follow.MasterDb == -43, "resume unchanged");
        Check(!Accepted(follow with { VolumeMode = (VolumeMode)99 }) && !Accepted(follow with { VolumeSourceId = "" }),
            "reject broken bindings");
        var restored = JsonSerializer.Deserialize<EngineSettings>(JsonSerializer.Serialize(follow))!;
        Check(Accepted(restored) && restored.VolumeMode == VolumeMode.Follow && restored.VolumeSourceId == play.Id &&
            restored.MasterDb == -43, "preset keeps ceiling and identity");
    }

    private static void Routes()
    {
        DeviceInfo[] devices = [
            new("mic", "Mic", true, Rate, 1, true),
            new("dac", "USB DAC", false, Rate, 2, true),
            new("dig", "Realtek Digital", false, Rate, 2, false),
            new("ear", "MOONDROP", false, Rate, 2, false),
            new("sub", "Realtek speaker", false, Rate, 2, false),
            new("main", "EDIFIER", false, Rate, 2, false)
        ];
        var cableIn = new DeviceInfo("cable-in", "CABLE Input", false, Rate, 2, false);
        var cableOut = new DeviceInfo("cable-out", "CABLE Output", true, Rate, 2, false);
        var cable = Routing.Initial([.. devices, cableIn, cableOut]);
        var loopback = Routing.Initial(devices);
        var none = Routing.Initial([]);
        Check(cable.InputId == cableOut.Id && !cable.Loopback && cable.Mode == RoutingMode.Mirror, "prefer cable");
        Check(cable.Outputs.Select(route => route.DeviceId).SequenceEqual(new[] { "main", "sub" }), "physical priority");
        Check(loopback.InputId == "dac" && loopback.Loopback && !Routing.CanOutput(loopback, devices[1]), "loopback default");
        Check(none.InputId == "" && none.Outputs.Length == 1 && !Accepted(none) && Accepted(none, false), "empty device list");
        Check(!Routing.CanOutput(cable, cableIn) && !Routing.CanOutput(cable, devices[0]) && Routing.CanOutput(cable, devices[1]), "cable and capture exclusion");
        Check(Routing.IsCable(cableOut with { Name = "cABle oUT (USB)" }) && !Routing.IsCable(cableIn), "virtual capture name");
        Check(!Routing.CanOutput(cable, cableIn with { Name = "CABLE In (USB)" }), "virtual render name");
        Check(Routing.Initial([devices[0]]).InputId == "", "no fallback to mic");
        var dac = devices[1] with { IsUsb = true };
        var headphones = devices[3] with { IsUsb = true };
        var configured = cable with { Outputs = [cable.Outputs[0], Routing.NewOutput(dac, 1) with { Enabled = false, DelayMs = 4.1, GainDb = -5 }] };
        var added = Routing.EnableUsbOutputs(configured, [dac, headphones, dac]);
        Check(added.Outputs.Length == 3 && added.Outputs[0] == configured.Outputs[0] && added.Outputs[2].DeviceId == headphones.Id, "add USB outputs");
        Check(added.Outputs[1] == (configured.Outputs[1] with { Enabled = true }) && Accepted(added), "restore USB parameters");
        Check(Routing.EnableUsbOutputs(added, [headphones, dac]).Outputs.SequenceEqual(added.Outputs), "USB idempotent");
        Check(Routing.EnableUsbOutputs(none, [dac]).Outputs.Single().DeviceId == dac.Id, "USB placeholder");
        var three = Setup with { Outputs = [FullChain, Sub, Flat with { Id = "route-C", DeviceId = "render-C", DelayMs = 10 }] };
        var split = Routing.SetMode(three, RoutingMode.Crossover, 123.45);
        var main = split.Outputs[0];
        var sub = split.Outputs[1];
        var filter = new FilterSpec(true, 123.45, 24, FilterType.LinkwitzRiley);
        Check(main.HighPass == filter && !main.LowPass.Enabled && main.Channel == ChannelMode.Stereo, "main crossover");
        Check(sub.LowPass == filter && !sub.HighPass.Enabled && sub.Channel == ChannelMode.Mono, "sub crossover");
        Check(three.Outputs[0] == FullChain && split.Outputs[2] == three.Outputs[2] && main.GainDb == FullChain.GainDb && Accepted(split), "unchanged other settings");
        Check(Routing.SetMode(split, RoutingMode.Crossover, 5).CrossoverHz == 20 &&
              Routing.SetMode(split, RoutingMode.Crossover, 28000).CrossoverHz == 20000, "cutoff clamp");
        var custom = Routing.SetMode(split, RoutingMode.Custom);
        Check(custom.Outputs.SequenceEqual(split.Outputs), "unlink preserves settings");
        var mirror = Routing.SetMode(split, RoutingMode.Mirror);
        Check(mirror.Outputs.All(route => !route.HighPass.Enabled && !route.LowPass.Enabled && route.Channel == ChannelMode.Stereo), "mirror");
        foreach (double difference in new[] { -2000, -4.236, 0, 4.234, 2000 })
        {
            var calibrated = Routing.Calibrated(split, main.Id, sub.Id, difference);
            Check(calibrated.Outputs[0].DelayMs == Math.Round(Math.Max(difference, 0), 2)
                && calibrated.Outputs[1].DelayMs == Math.Round(Math.Max(-difference, 0), 2)
                && calibrated.Outputs[2].DelayMs == 10 && Accepted(calibrated), $"calibration {difference}");
        }
        static void RejectCall(Func<EngineSettings> operation, string name)
        {
            try { operation(); Check(false, name); }
            catch (InvalidDataException) { Check(true, name); }
        }
        RejectCall(() => Routing.SetMode(Setup with { Outputs = [Flat] }, RoutingMode.Crossover), "one-route crossover");
        RejectCall(() => Routing.EnableUsbOutputs(cable, [devices[1]]), "USB branding alone");
        RejectCall(() => Routing.EnableUsbOutputs(loopback, [dac]), "USB loopback");
        RejectCall(() => Routing.EnableUsbOutputs(cable, [devices[0] with { IsUsb = true }]), "USB microphone");
        RejectCall(() => Routing.EnableUsbOutputs(cable, [cableIn with { IsUsb = true }]), "USB cable feedback");
        RejectCall(() => Routing.Calibrated(split, main.Id, main.Id, 1), "same output");
        RejectCall(() => Routing.Calibrated(split, main.Id, "missing", 1), "absent output");
        foreach (double value in new[] { 2000.01, -2000.01, double.PositiveInfinity, double.NaN })
            RejectCall(() => Routing.Calibrated(split, main.Id, sub.Id, value), $"calibration {value}");
        Console.WriteLine("Synthetic DeviceInfo only. Cable selection, default loopback, empty inputs, mirror/custom/crossover, calibration and 3-route preservation checked.");
    }

    private static void Presets()
    {
        int rejected = 0, valid = 0, startupOnly = 0;
        void Expect(EngineSettings setup, bool allowFile, bool allowStart, string label)
        {
            bool file = Accepted(setup, false);
            bool startup = Accepted(setup);
            Check(file == allowFile && startup == allowStart, $"{label} file={file} start={startup}");
            if (!allowFile) rejected++;
            else if (!allowStart) startupOnly++;
            else valid++;
        }
        void Invalid(EngineSettings setup, string label) => Expect(setup, false, false, label);
        void InvalidRoute(OutputSettings route, string label) => Invalid(Setup with { Outputs = [route] }, label);
        static OutputSettings WithBand(EqBand band) => Flat with { Eq = [.. Flat.Eq.Take(5), band] };
        var band = new EqBand(true, 1000, 3, 1);
        Expect(Setup, true, true, "base");
        Check(JsonSerializer.Deserialize<EngineSettings>("{}")!.Noise == null, "old presets bypass noise filter");
        var legacyJson = JsonSerializer.Serialize(new
        {
            Setup.InputId,
            Outputs = new[] { new { Flat.DeviceId, FullChain.Eq }, new { Sub.DeviceId, Sub.Eq } }
        });
        var legacy = JsonSerializer.Deserialize<EngineSettings>(legacyJson)!;
        Expect(legacy, true, true, "old preset without graphic EQ");
        Check(legacy.Outputs.All(route => route.GraphicEqDb.Length == GraphicEq.Count && route.GraphicEqDb.All(gain => gain == 0))
            && legacy.Outputs[0].Eq.SequenceEqual(FullChain.Eq), "old preset preserves PEQ and defaults to flat graphic EQ");
        double[] oldGains = Enumerable.Range(0, GraphicEq.LegacyCount).Select(index => index - 14.5).ToArray();
        var oldGraphicJson = JsonSerializer.Serialize(new
        {
            Setup.InputId,
            Outputs = new[] { new { Flat.DeviceId, FullChain.Eq, GraphicEqDb = oldGains }, new { Sub.DeviceId, Sub.Eq, GraphicEqDb = new double[GraphicEq.LegacyCount] } }
        });
        var migrated = JsonSerializer.Deserialize<EngineSettings>(oldGraphicJson)!;
        var migratedGains = migrated.Outputs[0].GraphicEqDb;
        Check(migratedGains.Length == GraphicEq.Count && migratedGains[0] == oldGains[0] && migratedGains[^1] == oldGains[^1] &&
            migratedGains.Zip(migratedGains.Skip(1), (lower, upper) => upper > lower).All(value => value) &&
            migrated.Outputs[1].GraphicEqDb.All(gain => gain == 0) &&
            migrated.Outputs[0].Eq.SequenceEqual(FullChain.Eq), "legacy 30-band graphic EQ expands on load and keeps six PEQ bands");
        var gains = legacy.Outputs[0].GraphicEqDb;
        gains[0] = -12;
        gains[16] = 3.5;
        gains[^1] = 12;
        Check(legacy.Outputs[1].GraphicEqDb.All(gain => gain == 0), "independent graphic EQ defaults");
        var split = Routing.SetMode(legacy, RoutingMode.Crossover);
        var restoredSplit = JsonSerializer.Deserialize<EngineSettings>(JsonSerializer.Serialize(split))!;
        Expect(restoredSplit, true, true, "linked graphic EQ inclusive limits");
        Check(restoredSplit.Outputs[0].GraphicEqDb.SequenceEqual(gains)
            && restoredSplit.Outputs[1].GraphicEqDb.All(gain => gain == 0), "per-output graphic EQ round trip");
        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            var powers = Enumerable.Repeat(1e-8, NoiseProfile.WindowSize(rate) / 2 + 1).ToArray();
            var profile = new NoiseProfile(Setup.InputId, false, rate, -53, powers);
            var filtered = Setup with { Noise = new NoiseSettings(profile) };
            var restored = JsonSerializer.Deserialize<EngineSettings>(JsonSerializer.Serialize(filtered))!;
            Expect(restored, true, true, "noise preset " + rate);
            Check(restored.Noise is { Enabled: true, ReductionDb: 12 } &&
                restored.Noise.Profile.Powers.SequenceEqual(powers), "saved spectrum " + rate);
            Invalid(filtered with { InputId = "another" }, "noise input changed");
            Invalid(filtered with { Loopback = true }, "noise flow changed");
            foreach (int limit in new[] { 2, 25 })
                Invalid(filtered with { Noise = new NoiseSettings(profile, false, limit) }, "noise strength");
            foreach (var bad in new NoiseProfile[]
            {
                null!, profile with { SampleRate = 16000 }, profile with { Powers = null! },
                profile with { Powers = [] }, profile with { Powers = new double[powers.Length] },
                profile with { Powers = [.. powers.Skip(1), 1.01] },
                profile with { Powers = [.. powers.Skip(1), double.NaN] }, profile with { Powers = [.. powers.Skip(1), -1] },
                profile with { LevelDb = double.PositiveInfinity }, profile with { LevelDb = 1 }
            }) Invalid(Setup with { Noise = new NoiseSettings(bad) }, "invalid noise profile");
        }
        var rich = Setup with { Outputs = [FullChain, Sub] };
        var json = JsonSerializer.Serialize(rich);
        var roundTrip = JsonSerializer.Deserialize<EngineSettings>(json)!;
        Check(JsonSerializer.Serialize(roundTrip) == json, "JSON round trip");
        Expect(roundTrip, true, true, "round trip");
        foreach (bool upper in new[] { false, true })
        {
            double boundary = upper ? 20000 : 20;
            var route = WithBand(new(true, boundary, upper ? 18 : -18, upper ? 20 : 0.1)) with
            {
                Name = new string('X', 80), GainDb = upper ? 12 : -60, DelayMs = upper ? 2000 : 0,
                HighPass = new(true, boundary, 6, FilterType.Butterworth)
            };
            Expect(Setup with { Outputs = [route], MasterDb = upper ? 0 : -60, CrossoverHz = boundary, BufferMs = upper ? 200 : 20 }, true, true, "inclusive limits");
        }
        Invalid(null!, "null settings");
        Invalid(Setup with { InputId = null! }, "null input id");
        Invalid(Setup with { InputName = null! }, "null input name");
        Invalid(Setup with { Outputs = null! }, "null outputs");
        Invalid(Setup with { Outputs = [] }, "no outputs");
        Invalid(Setup with { Mode = (RoutingMode)100 }, "mode");
        Invalid(Setup with { Mode = RoutingMode.Crossover, Outputs = [Flat] }, "only one linked output");
        Invalid(Setup with { Outputs = [Flat, Sub with { Id = Flat.Id }] }, "duplicate route id");
        InvalidRoute(null!, "null route");
        InvalidRoute(Flat with { Id = " " }, "empty id");
        InvalidRoute(Flat with { Name = new string('X', 81) }, "long name");
        InvalidRoute(Flat with { Name = null! }, "null name");
        InvalidRoute(Flat with { DeviceId = null! }, "null device id");
        InvalidRoute(Flat with { DeviceName = null! }, "null device name");
        InvalidRoute(Flat with { Channel = (ChannelMode)100 }, "channel");
        InvalidRoute(Flat with { HighPass = null! }, "null HP");
        InvalidRoute(Flat with { LowPass = null! }, "null LP");
        InvalidRoute(Flat with { LowPass = Flat.LowPass with { Type = (FilterType)100 } }, "filter family");
        InvalidRoute(Flat with { Eq = null! }, "null EQ");
        InvalidRoute(Flat with { Eq = Flat.Eq[..5] }, "five bands");
        InvalidRoute(Flat with { Eq = [.. Flat.Eq, band] }, "seven bands");
        InvalidRoute(WithBand(null!), "missing band");
        InvalidRoute(Flat with { GraphicEqDb = null! }, "null graphic EQ");
        InvalidRoute(Flat with { GraphicEqDb = [] }, "empty graphic EQ");
        InvalidRoute(Flat with { GraphicEqDb = gains[..^1] }, "short graphic EQ");
        InvalidRoute(Flat with { GraphicEqDb = [.. gains, 0] }, "long graphic EQ");
        foreach (int slope in new[] { 0, 6, 18, 30, 60 })
            InvalidRoute(Flat with { HighPass = Flat.HighPass with { Slope = slope } }, $"invalid LR slope {slope}");
        InvalidRoute(Flat with { LowPass = new(true, 80, 30, FilterType.Butterworth) }, "invalid BW slope");
        foreach (double value in new[] { 80.0, 81.0 })
            InvalidRoute(Flat with { HighPass = Flat.HighPass with { Enabled = true, Frequency = value }, LowPass = Flat.LowPass with { Enabled = true } }, "bandpass order");
        foreach (int value in new[] { 19, 201 }) Invalid(Setup with { BufferMs = value }, "buffer");
        static double[] Bad(double lower, double upper) => [lower - 0.001, upper + 0.001, double.NaN, double.NegativeInfinity, double.PositiveInfinity];
        foreach (double value in Bad(-60, 0)) Invalid(Setup with { MasterDb = value }, "master");
        foreach (double value in Bad(20, 20000))
        {
            Invalid(Setup with { CrossoverHz = value }, "crossover");
            InvalidRoute(Flat with { HighPass = Flat.HighPass with { Frequency = value } }, "HP frequency");
            InvalidRoute(Flat with { LowPass = Flat.LowPass with { Frequency = value } }, "LP frequency");
            InvalidRoute(WithBand(band with { Frequency = value }), "PEQ frequency");
        }
        foreach (double value in Bad(-60, 12)) InvalidRoute(Flat with { GainDb = value }, "route gain");
        foreach (double value in Bad(0, 2000)) InvalidRoute(Flat with { DelayMs = value }, "delay");
        foreach (double value in Bad(-18, 18)) InvalidRoute(WithBand(band with { GainDb = value }), "PEQ gain");
        foreach (double value in Bad(0.1, 20)) InvalidRoute(WithBand(band with { Q = value }), "PEQ Q");
        foreach (double value in Bad(-12, 12))
            InvalidRoute(Flat with { GraphicEqDb = [.. gains[..^1], value] }, $"graphic EQ gain {value}");
        Expect(Setup with { InputId = " " }, true, false, "no input");
        Expect(Setup with { Outputs = [Flat with { DeviceId = "" }] }, true, false, "unbound");
        Expect(Setup with { Outputs = [Flat with { Enabled = false }] }, true, false, "all disabled");
        Expect(Setup with { InputId = Flat.DeviceId }, true, false, "feedback");
        Expect(Setup with { Outputs = [Flat, Sub with { DeviceId = "RENDER-A" }] }, true, false, "duplicate device");
        Expect(Setup with { Outputs = [Flat, Sub with { Enabled = false, DeviceId = "" }] }, true, true, "disabled unbound route");
        int previousRejected = rejected;
        int previousValid = valid;
        var linked = Routing.SetMode(Setup, RoutingMode.Crossover, 83.25);
        var main = linked.Outputs[0];
        var sub = linked.Outputs[1];
        var mirror = Routing.SetMode(linked, RoutingMode.Mirror);
        Expect(JsonSerializer.Deserialize<EngineSettings>(JsonSerializer.Serialize(linked))!, true, true, "valid linked JSON");
        Expect(JsonSerializer.Deserialize<EngineSettings>(JsonSerializer.Serialize(mirror))!, true, true, "valid mirror JSON");
        Expect(linked with { Outputs = [main with { DelayMs = 2.12, GainDb = -6 }, sub with { Invert = true, Eq = FullChain.Eq }] }, true, true, "independent linked trims and PEQ");
        Invalid(Setup with { Mode = RoutingMode.Crossover }, "linked filters disabled");
        Invalid(linked with { CrossoverHz = 90 }, "linked cutoff mismatch");
        Invalid(linked with { Outputs = [sub, main] }, "swapped linked outputs");
        Invalid(linked with { Outputs = [main with { Channel = ChannelMode.Mono }, sub] }, "linked main mono");
        Invalid(linked with { Outputs = [main, sub with { Channel = ChannelMode.Stereo }] }, "linked sub stereo");
        Invalid(linked with { Outputs = [main with { HighPass = main.HighPass with { Enabled = false } }, sub] }, "linked HP missing");
        Invalid(linked with { Outputs = [main, sub with { LowPass = sub.LowPass with { Enabled = false } }] }, "linked LP missing");
        Invalid(linked with { Outputs = [main with { HighPass = main.HighPass with { Type = FilterType.Butterworth } }, sub] }, "linked HP type mismatch");
        Invalid(linked with { Outputs = [main, sub with { LowPass = sub.LowPass with { Slope = 48 } }] }, "linked LP slope mismatch");
        Invalid(linked with { Outputs = [main, sub with { LowPass = sub.LowPass with { Frequency = 90 } }] }, "linked LP cutoff mismatch");
        Invalid(mirror with { Outputs = [main, Sub] }, "mirror HP");
        Invalid(mirror with { Outputs = [Flat, Sub with { LowPass = sub.LowPass }] }, "mirror LP");
        Invalid(mirror with { Outputs = [Flat with { Channel = ChannelMode.Left }, Sub] }, "mirror left only");
        Expect(Setup with { InputId = "RENDER-a", Loopback = true }, true, false, "case-only feedback");
        Console.WriteLine($"Mode regressions: {rejected - previousRejected} malformed crossover/mirror presets, {valid - previousValid} valid mode presets, plus case-only feedback startup.");
        Console.WriteLine($"Preset expectations excluding edge probes: valid={valid} rejected by file and start={rejected} file allowed but startup rejected={startupOnly}. JSON round trip included.");
    }
}
