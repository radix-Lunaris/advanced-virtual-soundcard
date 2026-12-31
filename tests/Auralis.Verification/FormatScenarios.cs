using System.Runtime.InteropServices;
using Auralis.Core;

internal static class FormatScenarios
{
    internal static void Run(Action<string, Action> test)
    {
        test("WASAPI PCM/float format headers and interleaving roundtrip across 96 rate/channel combinations", () =>
        {
            int cases = 0;
            foreach (int channels in new[] { 2, 4, 6, 8 })
                foreach (int rate in new[] { 32000, 44100, 48000, 96000, 192000, 384000 })
                    foreach (var sample in new[] { (Bits: 16, Float: false), (Bits: 24, Float: false), (Bits: 32, Float: false), (Bits: 32, Float: true) })
                    {
                        IntPtr pointer = WasapiFormat.Allocate(rate, sample.Bits, sample.Float, true, channels);
                        IntPtr buffer = Marshal.AllocCoTaskMem(3 * channels * sample.Bits / 8);
                        try
                        {
                            var format = WasapiFormat.Parse(pointer);
                            Check(format.Channels == channels && format.SampleRate == rate && format.Bits == sample.Bits && format.IsFloat == sample.Float, "Header differs");
                            Check(format.BlockAlign == channels * sample.Bits / 8, "Frame alignment differs");
                            uint expectedMask = channels switch { 2 => 0x3, 4 => 0x33, 6 => 0x3F, _ => 0x63F };
                            Check(unchecked((uint)Marshal.ReadInt32(pointer, 20)) == expectedMask, "Speaker mask differs");
                            float[] source = new float[3 * channels];
                            for (int index = 0; index < source.Length; index++) source[index] = (index % channels + 1) * 0.08f * (index / channels == 1 ? -1 : 1);
                            float[] decoded = new float[source.Length];
                            format.Encode(source, buffer, 3);
                            format.Decode(buffer, decoded, 3, channels);
                            for (int index = 0; index < source.Length; index++) Near(source[index], decoded[index], 0.00004f);
                            cases++;
                        }
                        finally { Marshal.FreeCoTaskMem(pointer); Marshal.FreeCoTaskMem(buffer); }
                    }
            Check(cases == 96, "Format test coverage differs");
        });

        test("WASAPI mono maps only to front left/right and multichannel capture retains order", () =>
        {
            IntPtr monoPointer = WasapiFormat.Allocate(48000, 32, true, false, 1);
            IntPtr widePointer = WasapiFormat.Allocate(48000, 32, true, true, 8);
            IntPtr buffer = Marshal.AllocCoTaskMem(8 * sizeof(float));
            try
            {
                var mono = WasapiFormat.Parse(monoPointer);
                mono.Encode(new[] { 0.25f }, buffer, 1);
                float[] widened = new float[8];
                mono.Decode(buffer, widened, 1, 8);
                Near(0.25f, widened[0]); Near(0.25f, widened[1]);
                for (int index = 2; index < widened.Length; index++) Near(0, widened[index]);
                var wide = WasapiFormat.Parse(widePointer);
                float[] source = [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f];
                wide.Encode(source, buffer, 1);
                float[] quad = new float[4]; wide.Decode(buffer, quad, 1, 4);
                for (int index = 0; index < quad.Length; index++) Near(source[index], quad[index]);
            }
            finally { Marshal.FreeCoTaskMem(monoPointer); Marshal.FreeCoTaskMem(widePointer); Marshal.FreeCoTaskMem(buffer); }
        });

        test("WASAPI conversion rejects invalid frame bounds and sanitizes nonfinite samples", () =>
        {
            IntPtr pointer = WasapiFormat.Allocate(48000, 32, true, true, 4);
            IntPtr buffer = Marshal.AllocCoTaskMem(4 * sizeof(float));
            try
            {
                var format = WasapiFormat.Parse(pointer);
                float[] unsafeSamples = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2];
                format.Encode(unsafeSamples, buffer, 1);
                float[] sanitized = new float[4]; format.Decode(buffer, sanitized, 1, 4);
                Near(0, sanitized[0]); Near(0, sanitized[1]); Near(0, sanitized[2]); Near(1, sanitized[3]);
                Marshal.Copy(unsafeSamples, 0, buffer, unsafeSamples.Length);
                format.Decode(buffer, sanitized, 1, 4);
                Near(0, sanitized[0]); Near(0, sanitized[1]); Near(0, sanitized[2]); Near(2, sanitized[3]);
                Throws<ArgumentOutOfRangeException>(() => format.Encode(new float[3], buffer, 1));
                Throws<ArgumentOutOfRangeException>(() => format.Decode(buffer, new float[3], 1, 4));
                Throws<ArgumentOutOfRangeException>(() => format.Decode(buffer, new float[4], -1, 4));
                Throws<ArgumentOutOfRangeException>(() => format.Decode(buffer, new float[4], 1, 0));
                Throws<ArgumentNullException>(() => format.Encode(new float[4], IntPtr.Zero, 1));
                Throws<ArgumentNullException>(() => format.Decode(IntPtr.Zero, new float[4], 1, 4));
            }
            finally { Marshal.FreeCoTaskMem(pointer); Marshal.FreeCoTaskMem(buffer); }
            Throws<ArgumentOutOfRangeException>(() => WasapiFormat.Allocate(0, 16, false, true, 2));
            Throws<ArgumentOutOfRangeException>(() => WasapiFormat.Allocate(48000, 20, false, true, 2));
            Throws<ArgumentOutOfRangeException>(() => WasapiFormat.Allocate(48000, 16, true, true, 2));
            Throws<ArgumentOutOfRangeException>(() => WasapiFormat.Allocate(48000, 16, false, true, 3));
            Throws<ArgumentException>(() => WasapiFormat.Allocate(48000, 16, false, false, 8));
        });
    }

    private static void Near(float expected, float actual, float tolerance = 0.00001f) => Check(float.IsFinite(actual) && Math.Abs(expected - actual) <= tolerance, $"Expected {expected}, actual {actual}");
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}
