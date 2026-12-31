using Auralis.Core.Media;
using System.Text;

/// <summary>Only generated numerical fixtures; never reads external audio libraries.</summary>
public static class WaveCodecTests
{
    public static async Task<int> RunAsync(string directory)
    {
        string folder = Path.Combine(Path.GetFullPath(directory), "wave-codec");
        Directory.CreateDirectory(folder);
        int assertions = 0;
        void Assert(bool condition, string description)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException("Wave codec: " + description);
        }
        void Throws<T>(Action action, string description) where T : Exception
        {
            assertions++;
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException("Wave codec: expected " + typeof(T).Name + " for " + description);
        }
        async Task ThrowsAsync<T>(Func<Task> action, string description) where T : Exception
        {
            assertions++;
            try { await action(); }
            catch (T) { return; }
            throw new InvalidOperationException("Wave codec: expected " + typeof(T).Name + " for " + description);
        }
        void EqualSamples(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual, double tolerance, string description)
        {
            double greatestError = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                if (!float.IsFinite(actual[i])) throw new InvalidOperationException("Wave codec: non-finite " + description);
                greatestError = Math.Max(greatestError, Math.Abs((double)expected[i] - actual[i]));
            }
            Assert(greatestError <= tolerance, description + $" (greatest error {greatestError})");
        }

        // 20 combinations cross the streaming buffer boundary and exercise odd PCM24 data padding.
        foreach (WaveSampleEncoding encoding in Enum.GetValues<WaveSampleEncoding>())
        foreach (int channels in new[] { 1, 2, 6, 20, 80 })
        {
            string path = Path.Combine(folder, $"{encoding}-{channels}.wav");
            const int frames = 4101;
            float[] samples = new float[frames * channels];
            for (int frame = 0; frame < frames; frame++)
                for (int channel = 0; channel < channels; channel++)
                    samples[frame * channels + channel] = ((frame % 17) - 8) / 16f + channel * .001f;
            using (var writer = new WaveAudioWriter(path, 96000, channels, encoding))
            {
                writer.Write(samples.AsSpan(0, 77 * channels), 77);
                writer.Write(samples.AsSpan(77 * channels), frames - 77);
                Assert(writer.FramesWritten == frames, "writer frame count");
            }
            using var reader = new WaveAudioReader(path);
            Assert(reader.Channels == channels && reader.SampleRate == 96000 && reader.FrameCount == frames, "round-trip metadata");
            float[] result = new float[samples.Length];
            Assert(reader.Read(result, frames) == frames, "round-trip frame count");
            double tolerance = encoding switch
            {
                WaveSampleEncoding.Pcm16 => 1.6e-5,
                WaveSampleEncoding.Pcm24 => 6.1e-8,
                WaveSampleEncoding.Pcm32 => 5e-10,
                _ => 0
            };
            EqualSamples(samples, result, tolerance, $"{encoding} / {channels} channels");
            reader.Seek(123);
            float[] oneFrame = new float[channels];
            Assert(reader.Read(oneFrame, 1) == 1 && reader.PositionFrames == 124, "seek position");
            EqualSamples(samples.AsSpan(123 * channels, channels), oneFrame, tolerance, "seek sample");
            reader.Seek(frames);
            Assert(reader.Read(oneFrame, 1) == 0, "end of file");
            Throws<ArgumentOutOfRangeException>(() => reader.Seek(-1), "negative seek");
            Throws<ArgumentOutOfRangeException>(() => reader.Seek(frames + 1), "seek past end");
        }
        foreach (WaveSampleEncoding encoding in Enum.GetValues<WaveSampleEncoding>())
        {
            string path = Path.Combine(folder, encoding + "-clip.wav");
            float[] samples = [float.NaN, float.PositiveInfinity, -2, 2, -1, 1];
            using (var writer = new WaveAudioWriter(path, 48000, 1, encoding)) writer.Write(samples, samples.Length);
            using var reader = new WaveAudioReader(path);
            float[] result = new float[6];
            Assert(reader.Read(result, result.Length) == result.Length, "sanitation sample count");
            Assert(result[0] == 0 && result[1] == 0, "non-finite sanitation");
            Assert(encoding == WaveSampleEncoding.Float32
                ? result[2] == -2 && result[3] == 2
                : result[2] == -1 && result[3] <= 1 && result[3] > .999f, "float headroom and PCM clipping");
        }
        string existing = Path.Combine(folder, "Float32-1.wav");
        Throws<IOException>(() => new WaveAudioWriter(existing, 48000, 2, WaveSampleEncoding.Pcm16), "CreateNew protection");

        string rf64 = Path.Combine(folder, "rf64.wav");
        File.WriteAllBytes(rf64, MakeRf64());
        using (var reader = new WaveAudioReader(rf64))
        {
            float[] sample = new float[1];
            Assert(reader.FrameCount == 1 && reader.Read(sample, 1) == 1 && sample[0] == -.5f, "RF64 ds64 decoding");
        }
        byte[] invalid = MakeRf64();
        invalid[72] = 0; invalid[73] = 0;
        string malformed = Path.Combine(folder, "invalid.wav");
        File.WriteAllBytes(malformed, invalid);
        Throws<InvalidDataException>(() => new WaveAudioReader(malformed), "missing data chunk");

        // The installed system decoder is tested with generated PCM, without assuming optional compressed codecs.
        foreach (var format in new[]
        {
            (Rate: 48000, Channels: 2, Encoding: WaveSampleEncoding.Float32),
            (Rate: 44100, Channels: 1, Encoding: WaveSampleEncoding.Pcm16),
            (Rate: 48000, Channels: 6, Encoding: WaveSampleEncoding.Pcm24)
        })
        {
            string source = Path.Combine(folder, $"mf-input-{format.Rate}-{format.Channels}.wav");
            string cache = Path.Combine(folder, $"mf-cache-{format.Rate}-{format.Channels}.wav");
            float[] input = new float[3217 * format.Channels];
            for (int i = 0; i < input.Length; i++) input[i] = (i % 127 - 63) / 128f;
            using (var writer = new WaveAudioWriter(source, format.Rate, format.Channels, format.Encoding)) writer.Write(input, 3217);
            string decoded = await MediaFoundationDecode.DecodeToWaveAsync(source, cache);
            Assert(decoded == cache, "decoder cache path");
            using var expected = new WaveAudioReader(source);
            using var actual = new WaveAudioReader(cache);
            Assert(expected.SampleRate == actual.SampleRate && expected.Channels == actual.Channels && expected.FrameCount == actual.FrameCount, "native decoder format preservation");
            float[] expectedSamples = new float[input.Length], actualSamples = new float[input.Length];
            Assert(expected.Read(expectedSamples, 3217) == 3217 && actual.Read(actualSamples, 3217) == 3217, "decoded frame count");
            EqualSamples(expectedSamples, actualSamples, 1e-7, "native decoded samples");
        }
        string cancelledCache = Path.Combine(folder, "cancel.wav");
        await ThrowsAsync<OperationCanceledException>(() => MediaFoundationDecode.DecodeToWaveAsync(existing, cancelledCache, cancellationToken: new CancellationToken(true)), "pre-cancelled decode");
        Assert(!File.Exists(cancelledCache), "cancelled decode leaves no cache");
        string directCache = Path.Combine(folder, "mf-float-mono.wav");
        await MediaFoundationDecode.DecodeToWaveAsync(existing, directCache);
        Assert(File.Exists(directCache), "float mono decoding");
        string protectedPath = Path.Combine(folder, "exists-protected.wav");
        File.WriteAllText(protectedPath, "keep");
        await ThrowsAsync<IOException>(() => MediaFoundationDecode.DecodeToWaveAsync(existing, protectedPath), "decode CreateNew protection");
        Assert(File.ReadAllText(protectedPath) == "keep", "decode preserves existing file");
        Throws<ArgumentException>(() => MediaFoundationDecode.DecodeToWaveAsync("https://example.com/music.mp3", Path.Combine(folder, "remote.wav")), "remote URI rejected");
        string invalidInput = Path.Combine(folder, "invalid-media.bin"), invalidCache = Path.Combine(folder, "invalid-cache.wav");
        File.WriteAllText(invalidInput, "This is not an audio file.");
        await ThrowsAsync<InvalidOperationException>(() => MediaFoundationDecode.DecodeToWaveAsync(invalidInput, invalidCache), "invalid system decode");
        Assert(!File.Exists(invalidCache), "failed decode leaves no cache");
        return assertions;
    }

    private static byte[] MakeRf64()
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory, Encoding.ASCII, leaveOpen: true);
        void FourCC(string value) => writer.Write(Encoding.ASCII.GetBytes(value));
        FourCC("RF64"); writer.Write(uint.MaxValue); FourCC("WAVE");
        FourCC("ds64"); writer.Write(28u); writer.Write(74ul); writer.Write(2ul); writer.Write(1ul); writer.Write(0u);
        FourCC("fmt "); writer.Write(16u); writer.Write((ushort)1); writer.Write((ushort)1);
        writer.Write(48000u); writer.Write(96000u); writer.Write((ushort)2); writer.Write((ushort)16);
        FourCC("data"); writer.Write(uint.MaxValue); writer.Write((short)-16384);
        return memory.ToArray();
    }
}
