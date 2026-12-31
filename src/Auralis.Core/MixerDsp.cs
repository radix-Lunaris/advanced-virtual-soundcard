namespace Auralis.Core;

/// <summary>Interleaved float mixing. Use MixerSession for continuous processing histories.</summary>
public static class MixerDsp
{
    public static void Process(MixerConfiguration config, IReadOnlyDictionary<string, float[]> inputBlocks, IDictionary<string, float[]> outputBlocks, int frames)
    {
        ArgumentNullException.ThrowIfNull(config); config.Validate();
        if (frames < 0 || frames > 65536) throw new ArgumentOutOfRangeException(nameof(frames));
        new MixerPlan(config, inputBlocks, outputBlocks).Process(frames);
    }
}
/// <summary>Single-owner continuous mixer. PrepareConfiguration may run on a control thread; ApplyConfiguration and Process belong to the audio owner.</summary>
public sealed class MixerSession
{
    private readonly IReadOnlyDictionary<string, float[]> _inputs;
    private readonly IDictionary<string, float[]> _outputs;
    private MixerPlan _plan;
    public MixerSession(MixerConfiguration configuration, IReadOnlyDictionary<string, float[]> inputs, IDictionary<string, float[]> outputs)
    {
        ArgumentNullException.ThrowIfNull(configuration); configuration.Validate();
        _inputs = inputs; _outputs = outputs; _plan = new MixerPlan(configuration.Clone(), inputs, outputs);
    }
    public void UpdateConfiguration(MixerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration); configuration.Validate();
        var prepared = _plan.PrepareUpdate(configuration.Clone()); prepared.ApplyConfiguration(); _plan = prepared;
    }
    public void Process(int frames) => _plan.Process(frames);
}
internal sealed class MixerPlan
{
    private sealed record Input(string Id, float[] Source, float[] Processed, float[] PreFader, MultichannelChannelProcessor Processor, ChannelProcessing Settings, float Gain, float LeftGain, float RightGain, bool Audible);
    private readonly record struct MatrixTerm(int Destination, int Source, float Coefficient);
    private sealed record Route(Input Input, float Gain, int[]? Map, MatrixTerm[]? Matrix);
    private sealed record EffectInput(Input Input, float Gain, bool PreFader);
    private sealed record Effect(string Id, float[] InputBuffer, float[] OutputBuffer, MultichannelEffectProcessor Processor, AuxiliaryEffect Settings, EffectInput[] Sends, float Gain);
    private sealed record EffectReturn(Effect Effect, float Gain);
    private sealed record Bus(string Id, float[] Samples, Route[] Routes, EffectReturn[] Returns, MultichannelChannelProcessor Processor, ChannelProcessing Settings, SamplePeakLimiter? PeakLimiter, PeakLimiterSettings LimiterSettings, float Gain, bool Muted, bool Limiter);
    private readonly Input[] _inputs;
    private readonly Effect[] _effects;
    private readonly Bus[] _buses;
    private readonly IReadOnlyDictionary<string, float[]> _inputBuffers;
    private readonly IDictionary<string, float[]> _outputBuffers;
    private readonly int _channels, _sampleRate, _capacity;

    // The deferred constructor prepares immutable routing metadata and unused resources only.
    // Reused processors are never configured by the control thread while Process is active.
    public MixerPlan(MixerConfiguration config, IReadOnlyDictionary<string, float[]> inputs, IDictionary<string, float[]> outputs, MixerPlan? previous = null)
        : this(config, inputs, outputs, previous, false) { }
    private MixerPlan(MixerConfiguration config, IReadOnlyDictionary<string, float[]> inputs, IDictionary<string, float[]> outputs, MixerPlan? previous, bool deferred)
    {
        ArgumentNullException.ThrowIfNull(inputs); ArgumentNullException.ThrowIfNull(outputs);
        RealtimeDspWarmup.EnsurePrepared();
        _inputBuffers = inputs; _outputBuffers = outputs;
        _channels = config.ChannelsPerStrip; _sampleRate = config.SampleRate;
        int capacity = 65536;
        foreach (var input in config.Inputs)
        {
            if (!inputs.TryGetValue(input.Id, out var buffer) || buffer is null) throw new ArgumentException($"缺少输入缓冲区：{input.Id}", nameof(inputs));
            capacity = Math.Min(capacity, buffer.Length / _channels);
        }
        foreach (var output in config.Outputs)
        {
            if (!outputs.TryGetValue(output.Id, out var buffer) || buffer is null) throw new ArgumentException($"缺少输出缓冲区：{output.Id}", nameof(outputs));
            capacity = Math.Min(capacity, buffer.Length / _channels);
        }
        _capacity = capacity;
        bool reuse = previous is not null && previous._sampleRate == _sampleRate && previous._channels == _channels && previous._capacity >= capacity;
        bool anySolo = config.Inputs.Any(x => x.Solo);
        _inputs = config.Inputs.Select(input =>
        {
            var old = reuse ? previous!._inputs.FirstOrDefault(x => x.Id == input.Id) : null;
            var processor = old?.Processor ?? new MultichannelChannelProcessor(_sampleRate, _channels, capacity);
            processor.PrepareResources(input.Processing);
            float gain = DbToLinear(input.GainDb);
            return new Input(input.Id, inputs[input.Id], old?.Processed ?? new float[capacity * _channels], old?.PreFader ?? new float[capacity * _channels], processor, input.Processing, gain, gain * (input.Pan > 0 ? 1 - input.Pan : 1), gain * (input.Pan < 0 ? 1 + input.Pan : 1), !input.Muted && (!anySolo || input.Solo));
        }).ToArray();
        _effects = config.Effects.Select(settings =>
        {
            var old = reuse ? previous!._effects.FirstOrDefault(x => x.Id == settings.Id) : null;
            // An explicit bypass/kind change discards tails. Prepare a fresh chain off the audio
            // thread rather than clearing tens of MB of live reverb/delay histories at a boundary.
            bool sameKind = old is not null && old.Settings.Enabled == settings.Enabled && old.Settings.Kind == settings.Kind;
            var processor = sameKind ? old!.Processor : new MultichannelEffectProcessor(_sampleRate, _channels, capacity);
            processor.PrepareResources(settings);
            var sends = config.Inputs.Where(x => x.EffectSends.ContainsKey(settings.Id)).Select(x => new EffectInput(_inputs.First(i => i.Id == x.Id), DbToLinear(x.EffectSends[settings.Id]), x.PreFaderEffectSends.Contains(settings.Id))).ToArray();
            return new Effect(settings.Id, old?.InputBuffer ?? new float[capacity * _channels], old?.OutputBuffer ?? new float[capacity * _channels], processor, settings, sends, DbToLinear(settings.ReturnGainDb));
        }).ToArray();
        _buses = config.Outputs.Select(output =>
        {
            var routes = config.Routes.Where(x => x.OutputId == output.Id && x.Enabled).Select(route => CompileRoute(_inputs.First(x => x.Id == route.InputId), route)).ToArray();
            var returns = _effects.Where(fx => output.EffectReturns.ContainsKey(fx.Id)).Select(fx => new EffectReturn(fx, DbToLinear(output.EffectReturns[fx.Id]) * fx.Gain)).ToArray();
            var old = reuse ? previous!._buses.FirstOrDefault(x => x.Id == output.Id) : null;
            var processor = old?.Processor ?? new MultichannelChannelProcessor(_sampleRate, _channels, capacity);
            processor.PrepareResources(output.Processing);
            var limiter = old?.PeakLimiter;
            if (limiter is null && output.PeakLimiter.Enabled) limiter = new SamplePeakLimiter(_sampleRate, _channels);
            return new Bus(output.Id, outputs[output.Id], routes, returns, processor, output.Processing, limiter, output.PeakLimiter, DbToLinear(output.GainDb), output.Muted, output.Limiter);
        }).ToArray();
        if (!deferred) ApplyConfiguration();
    }
    /// <summary>Control-thread only. May allocate; does not change running coefficients, ring contents or histories.</summary>
    public MixerPlan PrepareUpdate(MixerConfiguration configuration) => new(configuration, _inputBuffers, _outputBuffers, this, true);
    /// <summary>Audio-owner only, once at a block boundary. All large resources were reserved by PrepareUpdate.</summary>
    public void ApplyConfiguration()
    {
        foreach (var input in _inputs) input.Processor.Configure(input.Settings);
        foreach (var effect in _effects) effect.Processor.Configure(effect.Settings);
        foreach (var bus in _buses) { bus.Processor.Configure(bus.Settings); bus.PeakLimiter?.Configure(bus.LimiterSettings); }
    }
    private Route CompileRoute(Input input, AudioRoute route)
    {
        if (route.ChannelMatrix is not null)
        {
            var map = new int[_channels]; Array.Fill(map, -1); bool unitMap = true;
            var terms = new List<MatrixTerm>();
            for (int d = 0; d < _channels; d++) for (int s = 0; s < _channels; s++)
            {
                float coefficient = route.ChannelMatrix[d * _channels + s]; if (coefficient == 0) continue;
                if (coefficient != 1 || map[d] != -1) unitMap = false;
                map[d] = s; terms.Add(new MatrixTerm(d, s, coefficient));
            }
            if (!unitMap) return new Route(input, DbToLinear(route.GainDb), null, terms.ToArray());
            return new Route(input, DbToLinear(route.GainDb), IsIdentity(map) ? null : map, null);
        }
        var explicitMap = route.ChannelMap?.ToArray();
        return new Route(input, DbToLinear(route.GainDb), explicitMap is not null && IsIdentity(explicitMap) ? null : explicitMap, null);
    }
    private static bool IsIdentity(int[] map) { for (int i = 0; i < map.Length; i++) if (map[i] != i) return false; return true; }
    public void Process(int frames)
    {
        if (frames < 0 || frames > 65536) throw new ArgumentOutOfRangeException(nameof(frames));
        if (frames > _capacity) throw new ArgumentException("输入或输出缓冲区过小。");
        int samples = frames * _channels;
        foreach (var input in _inputs)
        {
            for (int s = 0; s < samples; s++) input.Processed[s] = float.IsFinite(input.Source[s]) ? input.Source[s] : 0;
            input.Processor.Process(input.Processed.AsSpan(0, samples), frames);
            if (!input.Audible) { input.Processed.AsSpan(0, samples).Clear(); input.PreFader.AsSpan(0, samples).Clear(); continue; }
            input.Processed.AsSpan(0, samples).CopyTo(input.PreFader);
            for (int s = 0; s < samples; s += _channels)
            {
                input.Processed[s] *= input.LeftGain; input.Processed[s + 1] *= input.RightGain;
                for (int c = 2; c < _channels; c++) input.Processed[s + c] *= input.Gain;
            }
        }
        foreach (var effect in _effects)
        {
            effect.InputBuffer.AsSpan(0, samples).Clear();
            foreach (var send in effect.Sends)
            {
                float[] source = send.PreFader ? send.Input.PreFader : send.Input.Processed;
                for (int s = 0; s < samples; s++) effect.InputBuffer[s] += source[s] * send.Gain;
            }
            effect.Processor.Process(effect.InputBuffer.AsSpan(0, samples), effect.OutputBuffer.AsSpan(0, samples), frames);
        }
        foreach (var bus in _buses)
        {
            bus.Samples.AsSpan(0, samples).Clear();
            foreach (var route in bus.Routes)
            {
                if (route.Matrix is not null)
                {
                    for (int f = 0; f < frames; f++)
                    {
                        int offset = f * _channels;
                        foreach (var term in route.Matrix) bus.Samples[offset + term.Destination] += route.Input.Processed[offset + term.Source] * term.Coefficient * route.Gain;
                    }
                }
                else if (route.Map is not null)
                {
                    for (int f = 0; f < frames; f++) for (int d = 0; d < _channels; d++)
                    {
                        int s = route.Map[d]; if (s >= 0) bus.Samples[f * _channels + d] += route.Input.Processed[f * _channels + s] * route.Gain;
                    }
                }
                else for (int s = 0; s < samples; s++) bus.Samples[s] += route.Input.Processed[s] * route.Gain;
            }
            foreach (var returned in bus.Returns) for (int s = 0; s < samples; s++) bus.Samples[s] += returned.Effect.OutputBuffer[s] * returned.Gain;
            bus.Processor.Process(bus.Samples.AsSpan(0, samples), frames);
            for (int s = 0; s < samples; s++)
            {
                float value = bus.Muted ? 0 : bus.Samples[s] * bus.Gain;
                bus.Samples[s] = float.IsFinite(value) ? value : 0;
            }
            bus.PeakLimiter?.Process(bus.Samples.AsSpan(0, samples), frames);
            if (bus.Muted) bus.Samples.AsSpan(0, samples).Clear();
            else if (bus.Limiter) for (int s = 0; s < samples; s++) bus.Samples[s] = Math.Clamp(bus.Samples[s], -0.98f, 0.98f);
        }
    }
    public (float Compressor, float Gate, float DeEsser) GetReduction(string id)
    {
        foreach (var input in _inputs) if (input.Id == id) return input.Processor.Reduction;
        foreach (var bus in _buses) if (bus.Id == id) return bus.Processor.Reduction;
        return default;
    }
    public float GetLimiterReduction(string id)
    {
        foreach (var bus in _buses) if (bus.Id == id) return bus.PeakLimiter?.ReductionDb ?? 0;
        return 0;
    }
    private static float DbToLinear(float db) => MathF.Pow(10, db / 20);
}

/// <summary>Linked speaker pairs with independent center/LFE processing. Disabled chains allocate no delay histories.</summary>
internal sealed class MultichannelChannelProcessor(int sampleRate, int channels, int capacity)
{
    private ChannelProcessor[]? _pairs, _reservedPairs;
    private readonly (int Left, int Right)[] _layout = SpeakerChannelPairs.For(channels);
    private readonly AdvancedChannelProcessor _advanced = new(sampleRate, channels);
    private readonly float[] _pairBuffer = channels == 2 ? [] : new float[capacity * 2];
    private static bool Active(ChannelProcessing settings) => settings.Equalizer.Enabled || settings.Gate.Enabled || settings.Compressor.Enabled || settings.DeEsser.Enabled || settings.NoiseReduction.Enabled || settings.Chorus.Enabled || settings.Pitch.Enabled || settings.Mono || settings.InvertLeft || settings.InvertRight || settings.StereoWidth != 1 || settings.DelayMs != 0;
    public void PrepareResources(ChannelProcessing settings)
    {
        _advanced.PrepareResources(settings);
        var reserved = Volatile.Read(ref _reservedPairs);
        if (reserved is null && Active(settings))
        {
            var candidate = Enumerable.Range(0, _layout.Length).Select(_ => new ChannelProcessor(sampleRate)).ToArray();
            reserved = Interlocked.CompareExchange(ref _reservedPairs, candidate, null) ?? candidate;
        }
        if (reserved is not null) foreach (var pair in reserved) pair.PrepareResources(settings);
    }
    public void Configure(ChannelProcessing settings)
    {
        _advanced.Configure(settings);
        if (_pairs is null && Active(settings))
        {
            _pairs = Volatile.Read(ref _reservedPairs);
            if (_pairs is null) { PrepareResources(settings); _pairs = Volatile.Read(ref _reservedPairs); }
        }
        if (_pairs is not null) foreach (var pair in _pairs) pair.Configure(settings);
    }
    public void Process(Span<float> data, int frames)
    {
        if (_pairs is not null && channels == 2) _pairs[0].Process(data, frames);
        else if (_pairs is not null) for (int pair = 0; pair < _pairs.Length; pair++)
        {
            int left = _layout[pair].Left, right = _layout[pair].Right;
            for (int f = 0; f < frames; f++) { _pairBuffer[f * 2] = data[f * channels + left]; _pairBuffer[f * 2 + 1] = data[f * channels + (right < 0 ? left : right)]; }
            _pairs[pair].Process(_pairBuffer.AsSpan(0, frames * 2), frames);
            for (int f = 0; f < frames; f++) { data[f * channels + left] = _pairBuffer[f * 2]; if (right >= 0) data[f * channels + right] = _pairBuffer[f * 2 + 1]; }
        }
        _advanced.Process(data, frames);
    }
    public (float Compressor, float Gate, float DeEsser) Reduction
    {
        get
        {
            float compressor = 0, gate = 0, deEsser = 0;
            if (_pairs is not null) foreach (var pair in _pairs) { compressor = Math.Max(compressor, pair.CompressorReductionDb); gate = Math.Max(gate, pair.GateReductionDb); deEsser = Math.Max(deEsser, pair.DeEsserReductionDb); }
            return (Math.Max(compressor, _advanced.MultibandReductionDb), gate, deEsser);
        }
    }
}
internal sealed class MultichannelEffectProcessor(int sampleRate, int channels, int capacity)
{
    private AuxiliaryEffectProcessor[]? _pairs, _reservedPairs;
    private readonly (int Left, int Right)[] _layout = SpeakerChannelPairs.For(channels);
    private readonly float[] _input = channels == 2 ? [] : new float[capacity * 2];
    private readonly float[] _output = channels == 2 ? [] : new float[capacity * 2];
    public void PrepareResources(AuxiliaryEffect settings)
    {
        if (Volatile.Read(ref _reservedPairs) is null && settings.Enabled)
        {
            var candidate = Enumerable.Range(0, _layout.Length).Select(_ => new AuxiliaryEffectProcessor(sampleRate)).ToArray();
            Interlocked.CompareExchange(ref _reservedPairs, candidate, null);
        }
    }
    public void Configure(AuxiliaryEffect settings)
    {
        if (_pairs is null && settings.Enabled) { _pairs = Volatile.Read(ref _reservedPairs); if (_pairs is null) { PrepareResources(settings); _pairs = Volatile.Read(ref _reservedPairs); } }
        if (_pairs is not null) foreach (var pair in _pairs) pair.Configure(settings);
    }
    public void Process(ReadOnlySpan<float> input, Span<float> output, int frames)
    {
        if (_pairs is null) { output.Clear(); return; }
        if (channels == 2) { _pairs[0].Process(input, output, frames); return; }
        for (int pair = 0; pair < _pairs.Length; pair++)
        {
            int left = _layout[pair].Left, right = _layout[pair].Right;
            for (int f = 0; f < frames; f++) { _input[f * 2] = input[f * channels + left]; _input[f * 2 + 1] = input[f * channels + (right < 0 ? left : right)]; }
            _pairs[pair].Process(_input.AsSpan(0, frames * 2), _output.AsSpan(0, frames * 2), frames);
            for (int f = 0; f < frames; f++) { output[f * channels + left] = _output[f * 2]; if (right >= 0) output[f * channels + right] = _output[f * 2 + 1]; }
        }
    }
}
internal static class SpeakerChannelPairs
{
    public static (int Left, int Right)[] For(int channels) => channels switch
    {
        2 => [(0,1)], 4 => [(0,1),(2,3)],
        6 => [(0,1),(2,-1),(3,-1),(4,5)],
        8 => [(0,1),(2,-1),(3,-1),(4,5),(6,7)],
        _ => throw new ArgumentOutOfRangeException(nameof(channels))
    };
}
