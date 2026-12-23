namespace AudioDsp.Core;

public static class Routing
{
    public const string PhoneId = "audiodsp:phone";

    public static bool IsCable(DeviceInfo device) =>
        device.IsInput && (device.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
        || device.Name.Contains("CABLE Out ", StringComparison.OrdinalIgnoreCase)
        || device.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase));

    public static bool CanOutput(EngineSettings settings, DeviceInfo device) =>
        !device.IsInput && !StringComparer.OrdinalIgnoreCase.Equals(device.Id, settings.InputId) &&
        !device.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) &&
        !device.Name.Contains("CABLE In ", StringComparison.OrdinalIgnoreCase) &&
        !device.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);

    public static DeviceInfo[] VolumeSources(EngineSettings settings, DeviceInfo[] devices)
    {
        if (settings.InputId == PhoneId) return [];
        var input = devices.FirstOrDefault(device => device.IsInput != settings.Loopback &&
            StringComparer.OrdinalIgnoreCase.Equals(device.Id, settings.InputId));
        if (input == null) return [];
        if (!IsCable(input)) return [input];
        var playback = devices.Where(device => !device.IsInput &&
            (device.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
             device.Name.Contains("CABLE In ", StringComparison.OrdinalIgnoreCase)) &&
            ((!string.IsNullOrWhiteSpace(input.ControllerId) && !string.IsNullOrWhiteSpace(device.ControllerId))
                ? StringComparer.OrdinalIgnoreCase.Equals(input.ControllerId, device.ControllerId)
                : input.Name.Contains("(VB-Audio Virtual Cable)", StringComparison.OrdinalIgnoreCase) &&
                    device.Name.Contains("(VB-Audio Virtual Cable)", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(device => device.IsDefault)
            .ThenByDescending(device => device.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
        return [.. playback, input];
    }

    public static MasterLevel Master(EngineSettings settings, SourceVolume? level)
    {
        if (settings.VolumeMode == VolumeMode.Manual) return new(settings.MasterDb, settings.Muted);
        if (level == null || !StringComparer.OrdinalIgnoreCase.Equals(level.DeviceId, settings.VolumeSourceId) ||
            level.Percent is <= 0 or > 100 || level.Muted || !double.IsFinite(level.RelativeDb))
            return new(settings.MasterDb, true);
        double offset = settings.VolumeMode == VolumeMode.Follow ? Math.Min(0, level.RelativeDb) : 0;
        return new(settings.MasterDb + offset, settings.Muted);
    }

    public static OutputSettings NewOutput(DeviceInfo? device, int index) => new()
    {
        Name = $"输出 {index + 1:00}",
        DeviceId = device?.Id ?? "",
        DeviceName = device?.Name ?? ""
    };

    public static EngineSettings EnableUsbOutputs(EngineSettings settings, IEnumerable<DeviceInfo> devices)
    {
        var outputs = settings.Outputs.ToList();
        foreach (var device in devices)
        {
            if (!device.IsUsb || !CanOutput(settings, device) || string.IsNullOrWhiteSpace(device.Id))
                throw new InvalidDataException("请选择可用的 USB 播放设备。");
            bool Matches(OutputSettings output) => StringComparer.OrdinalIgnoreCase.Equals(output.DeviceId, device.Id);
            if (outputs.Any(output => Matches(output) && output.Enabled))
                continue;
            int index = outputs.FindIndex(Matches);
            if (index < 0 && outputs.Count == 1 && outputs[0].DeviceId.Length == 0)
                index = 0;
            if (index < 0)
                outputs.Add(NewOutput(device, outputs.Count));
            else
                outputs[index] = outputs[index] with { DeviceId = device.Id, DeviceName = device.Name, Enabled = true };
        }
        return settings with { Outputs = outputs.ToArray() };
    }

    public static EngineSettings Initial(DeviceInfo[] devices)
    {
        DeviceInfo? input = devices.FirstOrDefault(IsCable)
            ?? devices.FirstOrDefault(device => !device.IsInput && device.IsDefault)
            ?? devices.FirstOrDefault(device => !device.IsInput);
        var setup = new EngineSettings
        {
            InputId = input?.Id ?? "",
            InputName = input?.Name ?? "",
            Loopback = input?.IsInput != true,
            Mode = RoutingMode.Mirror
        };
        var physical = devices.Where(device => CanOutput(setup, device))
            .OrderByDescending(device => device.Name.Contains("EDIFIER", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(device => device.Name.Contains("Realtek", StringComparison.OrdinalIgnoreCase)
                && !device.Name.Contains("Digital", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(device => device.Name.Contains("MOONDROP", StringComparison.OrdinalIgnoreCase))
            .Take(2).Select(NewOutput).ToArray();
        return setup with { Outputs = physical.Length > 0 ? physical : [NewOutput(null, 0)] };
    }

    public static EngineSettings SetMode(EngineSettings settings, RoutingMode mode, double? crossoverHz = null)
    {
        var outputs = settings.Outputs.ToArray();
        double cutoff = Math.Clamp(crossoverHz ?? settings.CrossoverHz, 20, 20000);
        if (mode == RoutingMode.Crossover && outputs.Length < 2)
            throw new InvalidDataException("请先添加第二个输出，再启用 2.1 联动。");
        for (int index = 0; index < outputs.Length; index++)
        {
            var output = outputs[index];
            if (mode == RoutingMode.Mirror)
            {
                outputs[index] = output with
                {
                    HighPass = output.HighPass with { Enabled = false },
                    LowPass = output.LowPass with { Enabled = false },
                    Channel = ChannelMode.Stereo
                };
            }
            if (mode != RoutingMode.Crossover || index > 1)
                continue;
            var filter = new FilterSpec(true, cutoff, 24, FilterType.LinkwitzRiley);
            outputs[index] = output with
            {
                HighPass = filter with { Enabled = index == 0 },
                LowPass = filter with { Enabled = index == 1 },
                Channel = index == 0 ? ChannelMode.Stereo : ChannelMode.Mono
            };
        }
        return settings with { Outputs = outputs, Mode = mode, CrossoverHz = cutoff };
    }

    public static EngineSettings Calibrated(EngineSettings settings, string first, string second, double differenceMs)
    {
        if (first == second || !double.IsFinite(differenceMs) || Math.Abs(differenceMs) > 2000
            || !settings.Outputs.Any(route => route.Id == first) || !settings.Outputs.Any(route => route.Id == second))
            throw new InvalidDataException("校准结果或输出选择无效。");
        return settings with
        {
            Outputs = settings.Outputs.Select(route => route.Id == first
                ? route with { DelayMs = Math.Round(Math.Max(0, differenceMs), 2) }
                : route.Id == second ? route with { DelayMs = Math.Round(Math.Max(0, -differenceMs), 2) }
                : route).ToArray()
        };
    }

    public static void Validate(EngineSettings settings, bool starting = false)
    {
        if (settings is null || settings.InputId is null || settings.InputName is null ||
            settings.Outputs is not { Length: > 0 } || !Enum.IsDefined(settings.Mode))
            throw new InvalidDataException("预设格式错误，缺少输入或输出配置。");
        CheckNumber(settings.MasterDb, -60, 0, "主音量");
        if (settings.InputId == PhoneId && (settings.Loopback || settings.VolumeMode != VolumeMode.Manual))
            throw new InvalidDataException("手机麦克风仅支持手动主音量，不能用作系统回采。");
        if (!Enum.IsDefined(settings.VolumeMode) || settings.VolumeSourceId == null ||
            (settings.VolumeMode != VolumeMode.Manual && string.IsNullOrWhiteSpace(settings.VolumeSourceId)))
            throw new InvalidDataException("请检查 Windows 音量跟随模式与设备。");
        CheckNumber(settings.CrossoverHz, 20, 20000, "分频点");
        CheckNumber(settings.BufferMs, 20, 200, "缓冲");
        if (settings.Noise is { } noise)
        {
            var profile = noise.Profile;
            if (profile == null || string.IsNullOrWhiteSpace(profile.InputId) ||
                !StringComparer.OrdinalIgnoreCase.Equals(profile.InputId, settings.InputId) ||
                profile.Loopback != settings.Loopback || profile.SampleRate is not (44100 or 48000 or 96000) ||
                profile.Powers == null || profile.Powers.Length != NoiseProfile.WindowSize(profile.SampleRate) / 2 + 1 ||
                !profile.Powers.Any(power => power > 0) ||
                profile.Powers.Any(power => !double.IsFinite(power) || power is < 0 or > 1))
                throw new InvalidDataException("底噪频谱无效或与输入音源不匹配，请重新采集。");
            CheckNumber(profile.LevelDb, -160, 0, "底噪电平");
            CheckNumber(noise.ReductionDb, 3, 24, "降噪强度");
        }
        var ids = new HashSet<string>();
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in settings.Outputs)
        {
            if (route is null || string.IsNullOrWhiteSpace(route.Id) || !ids.Add(route.Id) ||
                route.DeviceId is null || route.DeviceName is null || route.Name is null ||
                route.Name.Length > 80 || !Enum.IsDefined(route.Channel) || route.Eq is not { Length: 6 } ||
                route.GraphicEqDb is not { Length: GraphicEq.Count })
                throw new InvalidDataException("预设中的输出标识、声道或均衡器数据无效。");
            CheckNumber(route.GainDb, -60, 12, "增益");
            CheckNumber(route.DelayMs, 0, 2000, "延迟");
            foreach (var spec in new[] { route.HighPass, route.LowPass })
            {
                if (spec is null || !Enum.IsDefined(spec.Type) || spec.Slope is not (6 or 12 or 18 or 24 or 36 or 48)
                    || (spec.Type == FilterType.LinkwitzRiley && spec.Slope is 6 or 18))
                    throw new InvalidDataException("滤波器类型或斜率无效。");
                CheckNumber(spec.Frequency, 20, 20000, "滤波频率");
            }
            if (route.HighPass.Enabled && route.LowPass.Enabled && route.HighPass.Frequency >= route.LowPass.Frequency)
                throw new InvalidDataException("带通设置中，高通频率需低于低通频率。");
            foreach (var band in route.Eq)
            {
                if (band is null)
                    throw new InvalidDataException("缺少均衡器参数。");
                CheckNumber(band.Frequency, 20, 20000, "均衡频率");
                CheckNumber(band.GainDb, -18, 18, "均衡增益");
                CheckNumber(band.Q, 0.1, 20, "Q 值");
            }
            foreach (double gain in route.GraphicEqDb)
                CheckNumber(gain, -GraphicEq.LimitDb, GraphicEq.LimitDb, "图示均衡增益");
            if (!starting || !route.Enabled)
                continue;
            if (string.IsNullOrWhiteSpace(route.DeviceId))
                throw new InvalidDataException($"请给「{route.Name}」选择设备或停用此路。");
            if (StringComparer.OrdinalIgnoreCase.Equals(route.DeviceId, settings.InputId))
                throw new InvalidDataException("不能把回采信号送回来源设备。");
            if (!devices.Add(route.DeviceId))
                throw new InvalidDataException("每台设备只能启用一次，请检查重复的输出。");
        }
        if (settings.Mode == RoutingMode.Crossover)
        {
            var linked = SetMode(settings, RoutingMode.Crossover);
            if (linked.Outputs[0] != settings.Outputs[0] || linked.Outputs[1] != settings.Outputs[1])
                throw new InvalidDataException("预设中的主箱和低音配置不符合 2.1 联动设置。");
        }
        if (settings.Mode == RoutingMode.Mirror && settings.Outputs.Any(output =>
            output.HighPass.Enabled || output.LowPass.Enabled || output.Channel != ChannelMode.Stereo))
            throw new InvalidDataException("同声播放预设需要使用全频立体声。");
        if (starting && (string.IsNullOrWhiteSpace(settings.InputId) || devices.Count == 0))
            throw new InvalidDataException("请先选择音源并启用至少一个物理输出。");
    }

    private static void CheckNumber(double value, double minimum, double maximum, string label)
    {
        if (!double.IsFinite(value) || value < minimum || value > maximum)
            throw new InvalidDataException($"{label}需要在 {minimum} 至 {maximum} 之间。");
    }
}
