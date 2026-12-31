namespace Auralis.Core;

public enum OutputBusKind
{
    Hardware,
    Virtual
}

/// <summary>Control-thread bus addresses. Audio routes continue to use the stable OutputBus.Id.</summary>
public static class OutputBusAddressing
{
    /// <summary>Old profiles without an address keep their original output-position A number.</summary>
    public static string GetAddress(MixerConfiguration configuration, OutputBus bus)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(bus);
        int index = configuration.Outputs.IndexOf(bus);
        if (index < 0) throw new ArgumentException("总线不属于当前配置。", nameof(bus));
        string address = bus.BusAddress ?? $"A{index + 1}";
        if (!IsCanonical(address)) throw new InvalidDataException("总线地址必须为 A1–A10 或 B1–B10。");
        return address;
    }

    public static OutputBusKind GetKind(MixerConfiguration configuration, OutputBus bus) =>
        GetAddress(configuration, bus)[0] == 'B' ? OutputBusKind.Virtual : OutputBusKind.Hardware;

    public static bool IsVirtual(MixerConfiguration configuration, OutputBus bus) =>
        GetKind(configuration, bus) == OutputBusKind.Virtual;

    public static int GetNumber(MixerConfiguration configuration, OutputBus bus) =>
        int.Parse(GetAddress(configuration, bus).AsSpan(1), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Changes the bus kind, clearing a previous endpoint binding while preserving route IDs.</summary>
    public static string AssignKind(MixerConfiguration configuration, OutputBus bus, bool isVirtual)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(bus);
        int index = configuration.Outputs.IndexOf(bus);
        if (index < 0) throw new ArgumentException("总线不属于当前配置。", nameof(bus));
        var resolved = ResolveUniqueAddresses(configuration);
        char prefix = isVirtual ? 'B' : 'A';
        string address = resolved[index];
        if (address[0] != prefix)
        {
            var used = resolved.Where((_, position) => position != index).ToHashSet(StringComparer.Ordinal);
            address = Enumerable.Range(1, 10).Select(number => $"{prefix}{number}").FirstOrDefault(value => !used.Contains(value))
                ?? throw new InvalidOperationException("该类输出总线已达到 10 条上限。");
            resolved[index] = address;
        }
        ApplyAddresses(configuration, bus, resolved, index);
        return address;
    }

    /// <summary>Assigns an exact endpoint-corresponding address, rejecting collisions before changing anything.</summary>
    public static string AssignAddress(MixerConfiguration configuration, OutputBus bus, string address)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(address);
        int index = configuration.Outputs.IndexOf(bus);
        if (index < 0) throw new ArgumentException("总线不属于当前配置。", nameof(bus));
        if (!IsCanonical(address)) throw new InvalidDataException("总线地址必须为 A1–A10 或 B1–B10。");
        var resolved = ResolveUniqueAddresses(configuration);
        if (resolved.Where((_, position) => position != index).Contains(address, StringComparer.Ordinal))
            throw new InvalidOperationException($"总线地址 {address} 已由另一条总线使用，请先更改该总线。");
        resolved[index] = address;
        ApplyAddresses(configuration, bus, resolved, index);
        return address;
    }

    internal static void ValidateAddresses(MixerConfiguration configuration) => _ = ResolveUniqueAddresses(configuration);

    private static void ApplyAddresses(MixerConfiguration configuration, OutputBus bus, string[] resolved, int index)
    {
        bool changed = GetAddress(configuration, bus) != resolved[index];
        // Freeze legacy peers so changing a kind or rearranging strips cannot renumber routes.
        for (int position = 0; position < resolved.Length; position++)
            configuration.Outputs[position].BusAddress = resolved[position];
        // A former physical sink must never keep playing under a B address, or vice versa.
        if (changed) bus.DeviceId = null;
        if (resolved[index][0] == 'B') bus.Exclusive = false;
    }

    private static string[] ResolveUniqueAddresses(MixerConfiguration configuration)
    {
        var addresses = new string[configuration.Outputs.Count];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < addresses.Length; index++)
        {
            addresses[index] = GetAddress(configuration, configuration.Outputs[index]);
            if (!used.Add(addresses[index])) throw new InvalidDataException("总线地址不可重复。");
        }
        return addresses;
    }

    private static bool IsCanonical(string address) =>
        address.Length is 2 or 3 && address[0] is 'A' or 'B' &&
        (address.Length == 2 && address[1] is >= '1' and <= '9' || address.Length == 3 && address[1] == '1' && address[2] == '0');
}
