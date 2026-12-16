using System.Runtime.InteropServices;
using AudioDsp.Core;
using NAudio.CoreAudioApi;

namespace AudioDsp.Audio;

internal static class AudioDevices
{
    internal static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;

    internal static DeviceInfo[] Enumerate()
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<DeviceInfo>();
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            var defaultId = GetDefaultId(enumerator, flow);
            var devices = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            var count = devices.Count;
            for (var index = 0; index < count; index++)
            {
                try
                {
                    using var device = devices[index];
                    var id = device.ID;
                    var name = device.FriendlyName;
                    var rate = 0;
                    var channels = 0;
                    try
                    {
                        using var client = device.AudioClient;
                        var format = client.MixFormat;
                        rate = format.SampleRate;
                        channels = format.Channels;
                    }
                    catch (Exception error) when (IsDeviceError(error))
                    {
                        if (device.State != DeviceState.Active)
                            continue;
                    }

                    var controller = ControllerId(device);
                    var usb = controller != null && (controller.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
                        || controller.Contains(@"}.USB\", StringComparison.OrdinalIgnoreCase));
                    result.Add(new DeviceInfo(id, name, flow == DataFlow.Capture, rate, channels,
                        IdComparer.Equals(defaultId, id), usb, controller));
                }
                catch (Exception error) when (IsDeviceError(error))
                {
                    continue;
                }
            }
        }
        return result.ToArray();
    }

    private static bool IsDeviceError(Exception error) =>
        error is COMException or IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidCastException or ArgumentException;

    internal static string? ControllerId(MMDevice device)
    {
        try
        {
            return device.Properties[PropertyKeys.PKEY_Device_ControllerDeviceId]?.Value as string;
        }
        catch (Exception error) when (IsDeviceError(error))
        {
            return null;
        }
    }

    private static string? GetDefaultId(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return device.ID;
        }
        catch (Exception error) when (IsDeviceError(error))
        {
            return null;
        }
    }

    internal static MMDevice Open(string id, DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(id);
        try
        {
            if (!IdComparer.Equals(device.ID, id) || device.State != DeviceState.Active)
                throw new InvalidOperationException("设备离线");
            if (device.DataFlow != flow)
                throw new InvalidOperationException(flow == DataFlow.Render ? "请选择播放设备" : "请选择录音设备");
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }
}

internal sealed record InputEndpoint(string Id, string Name, string InterfaceName, string? Controller, int SampleRate)
{
    internal static InputEndpoint FromDevice(MMDevice device, int rate) =>
        new(device.ID, device.FriendlyName, device.DeviceFriendlyName, AudioDevices.ControllerId(device), rate);

    internal static bool IsCable(string name) =>
        name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Virtual Cable", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CABLE In ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CABLE Out ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);

    internal bool IsVirtualCable => IsCable(Name) || IsCable(InterfaceName);

    internal bool WouldFeedBack(MMDevice destination)
    {
        if (AudioDevices.IdComparer.Equals(Id, destination.ID))
            return true;

        var cable = IsVirtualCable;
        var stereoMix = Name.Contains("立体声混音", StringComparison.Ordinal) ||
                        Name.Contains("Stereo Mix", StringComparison.OrdinalIgnoreCase) ||
                        Name.Contains("What U Hear", StringComparison.OrdinalIgnoreCase);
        if (!cable && !stereoMix)
            return false;

        var outputInterface = destination.DeviceFriendlyName;
        return (cable && (IsCable(destination.FriendlyName) || IsCable(outputInterface))) ||
               (!string.IsNullOrWhiteSpace(Controller) && AudioDevices.IdComparer.Equals(Controller, AudioDevices.ControllerId(destination))) ||
               (!string.IsNullOrWhiteSpace(InterfaceName) && InterfaceName != "Unknown" &&
                AudioDevices.IdComparer.Equals(InterfaceName, outputInterface));
    }
}
