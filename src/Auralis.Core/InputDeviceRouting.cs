namespace Auralis.Core;

/// <summary>Resolves a strip to a physical capture endpoint or an application's public virtual-input render endpoint.</summary>
public static class InputDeviceRouting
{
    public static Dictionary<string, string> ResolveInputs(MixerConfiguration configuration, IReadOnlyList<AudioDeviceInfo> devices)
    {
        ArgumentNullException.ThrowIfNull(configuration); ArgumentNullException.ThrowIfNull(devices);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in configuration.Inputs)
        {
            if (input.DeviceId == "external") continue;
            result.Add(input.Id, ResolveInputEndpoint(input, devices).Id);
        }
        return result;
    }

    /// <summary>Resolves an input alias for device pickers without opening devices or mutating the profile.</summary>
    public static bool TryResolveInputEndpoint(InputChannel input, IReadOnlyList<AudioDeviceInfo> devices, out AudioDeviceInfo? device, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(devices);
        device = null; reason = null;
        try { device = ResolveInputEndpoint(input, devices); return true; }
        catch (InvalidOperationException error) { reason = error.Message; return false; }
    }

    private static AudioDeviceInfo ResolveInputEndpoint(InputChannel input, IReadOnlyList<AudioDeviceInfo> devices)
    {
        if (input.DeviceId == "external") throw new InvalidOperationException("外部软件链路不使用 Windows 音频端点。");
        AudioDeviceInfo? device;
        if (input.DeviceId == "default")
            device = devices.FirstOrDefault(candidate => candidate.IsCapture && candidate.IsDefault && !VirtualDeviceNaming.TryParse(candidate.Name, out _, out _));
        else if (!string.IsNullOrWhiteSpace(input.DeviceId))
        {
            device = devices.FirstOrDefault(candidate => candidate.Id == input.DeviceId);
            // Old releases exposed the opposite capture endpoint for an Input cable.
            if (device is { IsCapture: true } && VirtualDeviceNaming.TryParse(device.Name, out var role, out int index) && role == VirtualDeviceRole.Input)
                device = ResolveVirtualInputPlayback(input, devices, index);
            // Reinstalling the one-way driver can replace its public render endpoint ID.
            // A saved Input role/index is a stable cable alias, but it is insufficient
            // for physical capture IDs: old pickers left that alias behind after a
            // physical selection. Restrict legacy recovery to complete render IDs.
            else if (device is null && IsWindowsRenderEndpointId(input.DeviceId) &&
                VirtualDeviceNaming.TryParse(input.ExpectedDeviceName ?? "", out var expectedRole, out int expectedIndex) && expectedRole == VirtualDeviceRole.Input)
                device = ResolveVirtualInputPlayback(input, devices, expectedIndex);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(input.ExpectedDeviceName)) throw new InvalidOperationException($"请为“{input.Name}”选择输入设备。");
            var matches = devices.Where(candidate => IsInputEndpoint(candidate) && VirtualDeviceNaming.MatchesExpectedName(candidate.Name, input.ExpectedDeviceName)).ToArray();
            if (matches.Length > 1) throw new InvalidOperationException($"“{input.Name}”匹配多个设备，请在控制台选择明确设备。");
            device = matches.SingleOrDefault();
        }
        if (device is null)
        {
            if (!string.IsNullOrWhiteSpace(input.DeviceId) && input.DeviceId != "default")
                throw new InvalidOperationException($"找不到输入“{input.Name}”原先选择的设备，请重新选择输入设备。");
            throw new InvalidOperationException($"找不到输入“{input.Name}”（{input.ExpectedDeviceName ?? input.DeviceId}）。请安装 Auralis 虚拟驱动，或为该通道重新选择输入设备。");
        }
        if (!IsInputEndpoint(device))
            throw new InvalidOperationException($"“{device.Name}”不能作为此输入来源。虚拟输入请选择应用播放端点，物理输入请选择录音设备。");
        return device;
    }

    private static AudioDeviceInfo? ResolveVirtualInputPlayback(InputChannel input, IReadOnlyList<AudioDeviceInfo> devices, int index)
    {
        var matches = devices.Where(candidate => candidate.IsVirtual && !candidate.IsCapture &&
            VirtualDeviceNaming.TryParse(candidate.Name, out var role, out int candidateIndex) &&
            role == VirtualDeviceRole.Input && candidateIndex == index).ToArray();
        if (matches.Length > 1) throw new InvalidOperationException($"“{input.Name}”匹配多个虚拟播放端点，请在控制台选择明确设备。");
        return matches.SingleOrDefault();
    }

    private static bool IsWindowsRenderEndpointId(string id)
    {
        const string prefix = "{0.0.0.00000000}.";
        return id.Length == prefix.Length + 38 && id.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(id.AsSpan(prefix.Length), "B", out _);
    }

    public static bool IsInputEndpoint(AudioDeviceInfo device) =>
        VirtualDeviceNaming.TryParse(device.Name, out var role, out _)
            ? role == VirtualDeviceRole.Input && !device.IsCapture
            : device.IsCapture;
}
