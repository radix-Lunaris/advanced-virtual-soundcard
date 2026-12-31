namespace Auralis.Core;

/// <summary>Completes saved scenes to the installed strip inventory without changing existing routing.</summary>
public static class InstalledChannelTopology
{
    public static MixerConfiguration Expand(MixerConfiguration configuration, int inputCount, int outputCount)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (inputCount is < 1 or > 10 || outputCount is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(inputCount), "输入和输出数量必须为 1–10。");
        configuration.Validate();
        if (configuration.Inputs.Count > inputCount || configuration.Outputs.Count > outputCount)
            throw new InvalidDataException(
                $"此配置需要 {configuration.Inputs.Count} 路输入和 {configuration.Outputs.Count} 路输出，" +
                $"当前安装允许 {inputCount} 路输入和 {outputCount} 路输出。请重新运行安装程序增加通道数量。");

        var result = configuration.Clone();
        var originalInputs = configuration.Inputs.Select(input => input.Id).ToHashSet(StringComparer.Ordinal);
        var originalOutputs = configuration.Outputs.Select(output => output.Id).ToHashSet(StringComparer.Ordinal);
        var inputIds = new HashSet<string>(originalInputs, StringComparer.Ordinal);
        var outputIds = new HashSet<string>(originalOutputs, StringComparer.Ordinal);
        var addresses = result.Outputs.Select(output => OutputBusAddressing.GetAddress(result, output)).ToHashSet(StringComparer.Ordinal);
        for (int number = result.Inputs.Count + 1; number <= inputCount; number++)
            result.Inputs.Add(new InputChannel
            {
                Id = AllocateId(inputIds, $"in-{number}"),
                Name = VirtualDeviceNaming.GetInputName(number),
                ExpectedDeviceName = VirtualDeviceNaming.GetInputName(number)
            });
        for (int number = result.Outputs.Count + 1; number <= outputCount; number++)
        {
            string preferred = $"A{number}";
            string address = addresses.Contains(preferred)
                ? Enumerable.Range(1, 10).Select(index => $"A{index}").First(candidate => !addresses.Contains(candidate))
                : preferred;
            addresses.Add(address);
            result.Outputs.Add(new OutputBus
            {
                Id = AllocateId(outputIds, $"out-{number}"), BusAddress = address, Name = $"输出总线 {number}",
                // New buses have no physical binding or auxiliary return.
                DeviceId = null, EffectReturns = new(StringComparer.Ordinal)
            });
        }
        foreach (var input in result.Inputs)
            foreach (var output in result.Outputs)
                if (!originalInputs.Contains(input.Id) || !originalOutputs.Contains(output.Id))
                    result.Routes.Add(new AudioRoute { InputId = input.Id, OutputId = output.Id, Enabled = false });
        result.Validate();
        return result;
    }

    private static string AllocateId(HashSet<string> used, string preferred)
    {
        if (used.Add(preferred)) return preferred;
        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{preferred}-{suffix}";
            if (used.Add(candidate)) return candidate;
        }
    }
}
