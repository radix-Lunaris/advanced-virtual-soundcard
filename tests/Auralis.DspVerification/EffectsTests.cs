using Auralis.Core;

internal static class EffectsTests
{
    public static void Run(Action<string, Action> Test)
    {
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
void Near(float expected, float actual, float tolerance = 0.00001f) =>
    Check(float.IsFinite(actual) && Math.Abs(actual - expected) <= tolerance, $"Expected {expected}; actual {actual}");
void Throws<T>(Action body) where T : Exception
{
    try { body(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}
AuxiliaryEffect Delay(float timeMs = 10, float feedback = 0) => new()
{
    Kind = AuxiliaryEffectKind.Delay, Enabled = true,
    Delay = new DelaySettings { TimeMs = timeMs, Feedback = feedback, PingPong = false, LowPassHz = 22000 }
};
float[] Run(AuxiliaryEffect settings, float[] input, int packetFrames = 256)
{
    var processor = new AuxiliaryEffectProcessor(); processor.Configure(settings);
    var output = new float[input.Length];
    for (int position = 0; position < input.Length / 2; position += packetFrames)
    {
        int count = Math.Min(packetFrames, input.Length / 2 - position);
        processor.Process(input.AsSpan(position * 2, count * 2), output.AsSpan(position * 2, count * 2), count);
    }
    return output;
}

Test("Disabled auxiliary is silent and clears previous output", () =>
{
    var processor = new AuxiliaryEffectProcessor(); processor.Configure(new AuxiliaryEffect());
    float[] input = [0.2f, -0.4f], output = [1, 1]; processor.Process(input, output, 1);
    Near(0, output[0]); Near(0, output[1]); Near(0.2f, input[0]);
});
Test("Delay produces wet-only impulse at selected time with separate channels", () =>
{
    var input = new float[2000]; input[0] = 0.75f; input[1] = -0.25f;
    var output = Run(Delay(), input);
    for (int frame = 0; frame < 1000; frame++)
    {
        Near(frame == 480 ? 0.75f : 0, output[frame * 2]);
        Near(frame == 480 ? -0.25f : 0, output[frame * 2 + 1]);
    }
});
Test("Maximum two-second delay stays within fixed storage", () =>
{
    var input = new float[96004 * 2]; input[0] = 0.5f;
    var output = Run(Delay(2000), input);
    Near(0.5f, output[96000 * 2]);
    Check(output.Take(96000 * 2).All(x => x == 0), "Delay leaked before selected tap");
});
Test("Ping-pong feedback crosses to the other channel", () =>
{
    var settings = Delay(10, 0.5f); settings.Delay.PingPong = true;
    var input = new float[1500 * 2]; input[0] = 1; var output = Run(settings, input);
    Near(1, output[480 * 2]); Near(0, output[480 * 2 + 1]);
    Check(output[960 * 2 + 1] > 0.4f && output[960 * 2 + 1] < 0.51f, "Second echo did not cross to right");
    Near(0, output[960 * 2]); Check(output.All(float.IsFinite), "Nonfinite feedback");
});
Test("Configuration refresh preserves delay tail", () =>
{
    var processor = new AuxiliaryEffectProcessor(); var settings = Delay(); processor.Configure(settings);
    float[] impulse = [1, 0]; var first = new float[2]; processor.Process(impulse, first, 1);
    settings.ReturnGainDb = -6; processor.Configure(settings);
    var rest = new float[500 * 2]; processor.Process(new float[rest.Length], rest, 500);
    Near(1, rest[479 * 2]);
});
Test("Reverb has no dry leak, creates stereo tail and decays", () =>
{
    var input = new float[48000 * 4 * 2]; input[0] = 0.5f;
    var output = Run(new AuxiliaryEffect { Kind = AuxiliaryEffectKind.Reverb, Enabled = true }, input);
    Check(output.Take(2000 * 2).All(x => x == 0), "Unexpected direct or early reverb signal");
    Check(output.Skip(2000 * 2).Take(48000 * 2).Any(x => Math.Abs(x) > 0.0001), "Reverb produced no audible tail");
    Check(Enumerable.Range(2000, 20000).Any(i => output[i * 2] != output[i * 2 + 1]), "Tail is not stereo");
    double early = output.Take(48000 * 2).Sum(x => (double)x * x);
    double late = output.Skip(48000 * 3 * 2).Sum(x => (double)x * x);
    Check(late < early * 0.001, $"Tail did not decay: early={early}; late={late}");
    Check(output.All(float.IsFinite), "Nonfinite reverb output");
});
Test("Fragmented processing is sample-identical for both algorithms", () =>
{
    var input = new float[8000 * 2];
    for (int i = 0; i < input.Length; i++) input[i] = ((i * 17 % 101) - 50) / 400f;
    foreach (var settings in new[] { Delay(12.75f, 0.7f), new AuxiliaryEffect { Enabled = true, Kind = AuxiliaryEffectKind.Reverb } })
        Check(Run(settings, input, 17).SequenceEqual(Run(settings, input, 8000)), "Packet size changed effect output");
});
Test("Delay permits in-place processing", () =>
{
    var settings = Delay(); var expectedInput = new float[1000 * 2]; expectedInput[0] = 0.4f;
    var expected = Run(settings, expectedInput); var inplace = (float[])expectedInput.Clone();
    var processor = new AuxiliaryEffectProcessor(); processor.Configure(settings); processor.Process(inplace, inplace, 1000);
    Check(inplace.SequenceEqual(expected), "In-place processing differs");
});
Test("Disabling and re-enabling discards stale audio", () =>
{
    var settings = Delay(); var processor = new AuxiliaryEffectProcessor(); processor.Configure(settings);
    processor.Process(new[] { 1f, 1f }, new float[2], 1);
    settings.Enabled = false; processor.Configure(settings); settings.Enabled = true; processor.Configure(settings);
    var output = new float[1000 * 2]; processor.Process(new float[output.Length], output, 1000);
    Check(output.All(x => x == 0), "Disabled effect retained an old echo");
});
Test("Nonfinite samples cannot contaminate effect state", () =>
{
    foreach (var kind in new[] { AuxiliaryEffectKind.Delay, AuxiliaryEffectKind.Reverb })
    {
        var input = new float[5000 * 2]; input[0] = float.NaN; input[1] = float.PositiveInfinity; input[50] = 0.4f;
        Check(Run(new AuxiliaryEffect { Kind = kind, Enabled = true }, input).All(float.IsFinite), "Nonfinite effect state");
    }
});
Test("Audio hot path does not allocate managed objects", () =>
{
    var processor = new AuxiliaryEffectProcessor(); processor.Configure(new AuxiliaryEffect { Enabled = true });
    var input = new float[256 * 2]; var output = new float[input.Length];
    for (int pass = 0; pass < 32; pass++) processor.Process(input, output, 256);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int pass = 0; pass < 1000; pass++) processor.Process(input, output, 256);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Check(bytes == 0, $"Audio processing allocated {bytes} bytes");
});
Test("Invalid buffer lengths are rejected", () =>
{
    var processor = new AuxiliaryEffectProcessor();
    Throws<ArgumentOutOfRangeException>(() => processor.Process(new float[2], new float[2], -1));
    Throws<ArgumentOutOfRangeException>(() => processor.Process(new float[2], new float[2], 2));
    Throws<ArgumentOutOfRangeException>(() => processor.Process(new float[2], Array.Empty<float>(), 1));
});
Test("Auxiliary effects support 384 kHz without nonfinite output", () =>
{
    foreach (var kind in new[] { AuxiliaryEffectKind.Delay, AuxiliaryEffectKind.Reverb })
    {
        var processor = new AuxiliaryEffectProcessor(384000);
        processor.Configure(new AuxiliaryEffect { Enabled = true, Kind = kind });
        var input = new float[256 * 2]; var output = new float[input.Length]; input[0] = 0.5f;
        processor.Process(input, output, 256); Array.Clear(input);
        for (int pass = 0; pass < 600; pass++)
        {
            processor.Process(input, output, 256);
            Check(output.All(float.IsFinite), "Nonfinite 384 kHz effect output");
        }
    }
});

    }
}
