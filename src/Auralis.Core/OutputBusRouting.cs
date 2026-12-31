namespace Auralis.Core;

public sealed record OutputClockSelection(string? BusId, string Description, bool IsFallback);

/// <summary>Control-thread resolution of A hardware playback and B private-bridge recording outputs.</summary>
public static class OutputBusRouting
{
    /// <summary>Resolves A render or B capture endpoint identities without opening or changing any device.
    /// B endpoint IDs identify the public recording destination; audio reaches it through the private KS bridge.</summary>
    public static Dictionary<string, string> ResolveOutputs(MixerConfiguration configuration, IReadOnlyList<AudioDeviceInfo> devices)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(devices);
        OutputBusAddressing.ValidateAddresses(configuration);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in configuration.Outputs)
        {
            // External links consume OutputsProcessed directly; they are not Windows recording endpoints.
            if (output.DeviceId == "external") continue;
            string address = OutputBusAddressing.GetAddress(configuration, output);
            AudioDeviceInfo? device;
            if (OutputBusAddressing.IsVirtual(configuration, output))
            {
                device = ResolveVirtualBusEndpoint(configuration, output, devices);
            }
            else
            {
                // An explicitly unbound A bus remains available to the internal recorder/network taps.
                if (string.IsNullOrWhiteSpace(output.DeviceId)) continue;
                device = output.DeviceId == "default"
                    ? devices.FirstOrDefault(candidate => !candidate.IsCapture && candidate.IsDefault)
                    : devices.FirstOrDefault(candidate => !candidate.IsCapture && candidate.Id == output.DeviceId);
                if (device is null)
                    throw new InvalidOperationException($"找不到输出“{output.Name}”（{address}）对应的播放设备，请重新选择设备。");
                if (!IsHardwarePlaybackDevice(device))
                    throw new InvalidOperationException($"{address} 是硬件输出，不能连接虚拟设备“{device.Name}”。请选择物理播放设备，或将目标设为对应 B 总线。");
            }
            if (!used.Add(device.Id))
                throw new InvalidOperationException($"输出设备“{device.Name}”被多条输出总线选中。每个输出设备只能由一条总线打开。");
            result.Add(output.Id, device.Id);
        }
        return result;
    }

    /// <summary>A1 is the preferred hardware clock; fallbacks are deterministic and described explicitly.</summary>
    public static OutputClockSelection SelectMasterClock(MixerConfiguration configuration, IReadOnlyDictionary<string, string> resolvedOutputs, bool externalClockActive = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(resolvedOutputs);
        OutputBusAddressing.ValidateAddresses(configuration);
        if (externalClockActive) return new(null, "外部 ASIO / 软件主时钟", false);
        // A Bus bridge can accept frames while no receiving application is running. Its queue
        // capacity is not an audio-device clock, so B destinations must never become the master.
        var available = configuration.Outputs.Where(output => !OutputBusAddressing.IsVirtual(configuration, output) && resolvedOutputs.ContainsKey(output.Id))
            .OrderBy(output => OutputBusAddressing.GetNumber(configuration, output)).ToArray();
        var preferred = available.FirstOrDefault(output => OutputBusAddressing.GetAddress(configuration, output) == "A1");
        if (preferred is not null) return new(preferred.Id, "A1 硬件主时钟", false);
        var fallback = available.FirstOrDefault();
        return fallback is null
            ? new(null, "软件主时钟（A1 未连接）", true)
            : new(fallback.Id, $"备用主时钟 {OutputBusAddressing.GetAddress(configuration, fallback)}（A1 未连接）", true);
    }

    public static string? GetMasterOutputId(MixerConfiguration configuration, IReadOnlyDictionary<string, string> resolvedOutputs, bool externalClockActive = false) =>
        SelectMasterClock(configuration, resolvedOutputs, externalClockActive).BusId;

    /// <summary>Resolves a B endpoint alias for device pickers without mutating a profile or accessing Windows.</summary>
    public static bool TryResolveVirtualBusEndpoint(MixerConfiguration configuration, OutputBus bus, IReadOnlyList<AudioDeviceInfo> devices, out AudioDeviceInfo? device, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(devices);
        device = null; reason = null;
        try
        {
            OutputBusAddressing.ValidateAddresses(configuration);
            device = ResolveVirtualBusEndpoint(configuration, bus, devices);
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException)
        {
            reason = error.Message;
            return false;
        }
    }

    /// <summary>Recognizes this driver's Bus role and complete 1-10 index, independently of old/new endpoint direction.</summary>
    public static bool TryGetVirtualBusNumber(AudioDeviceInfo device, out int number)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (VirtualDeviceNaming.TryParse(device.Name, out var role, out number) && role == VirtualDeviceRole.Bus) return true;
        number = 0;
        return false;
    }

    public static bool IsHardwarePlaybackDevice(AudioDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return !device.IsCapture && !device.IsVirtual && !VirtualDeviceNaming.TryParse(device.Name, out _, out _);
    }

    private static AudioDeviceInfo ResolveVirtualBusEndpoint(MixerConfiguration configuration, OutputBus output, IReadOnlyList<AudioDeviceInfo> devices)
    {
        string address = OutputBusAddressing.GetAddress(configuration, output);
        if (!OutputBusAddressing.IsVirtual(configuration, output))
            throw new InvalidOperationException($"{address} 不是 B 虚拟总线。");
        int number = OutputBusAddressing.GetNumber(configuration, output);
        if (output.DeviceId is "default" or "external")
            throw new InvalidOperationException($"{address} 当前使用{(output.DeviceId == "default" ? "系统默认播放设备" : "外部软件链路")}，未绑定 Windows 虚拟录音端点。");
        var selected = string.IsNullOrWhiteSpace(output.DeviceId) ? null : devices.FirstOrDefault(candidate => candidate.Id == output.DeviceId);
        if (selected is not null && !IsBusEndpoint(selected, number))
            throw new InvalidOperationException($"{address} 只能连接同编号的{VirtualDeviceNaming.GetBusName(number)}，不能连接“{selected.Name}”。");
        if (selected is { IsCapture: true }) return selected;
        // Old releases saved a Bus render endpoint ID. It may have disappeared after installing
        // the one-way driver. The persistent B address is its exact role/index alias; never
        // substitute a physical device or another numbered virtual bus. A private KS bridge
        // uses this destination identity without opening the public recording endpoint.
        var matches = devices.Where(candidate => candidate.IsCapture && IsBusEndpoint(candidate, number)).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException($"{address} 匹配多个{VirtualDeviceNaming.GetBusName(number)}录音端点，请选择明确设备。");
        return matches.SingleOrDefault() ?? throw new InvalidOperationException($"{address} 对应的{VirtualDeviceNaming.GetBusName(number)}录音端点不可用。请安装相应数量的虚拟总线，或在 Windows 中启用该录音设备后重试。");
    }

    private static bool IsBusEndpoint(AudioDeviceInfo device, int number) =>
        TryGetVirtualBusNumber(device, out int index) && index == number;
}
