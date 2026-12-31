using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    /// <summary>Exercises the real UI configuration coordinator and audio worker using generated constants only.</summary>
    internal async Task VerifyHotConfigurationForSmokeAsync()
    {
        if (!_smokeTesting) throw new InvalidOperationException("音频配置验证只能在 smoke 模式执行。");
        var original = _configuration; bool originalClosing = _closing; int starts = 0, checks = 0, suppliedChannels = 2, connectionState = 1; bool rejectAll = false;
        long observedLeft = 0, observedRight = 0, observedBlocks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Hot configuration verification: " + message);
            checks++;
        }
        void ValidateSoftwareOnly(MixerConfiguration configuration)
        {
            Interlocked.Increment(ref starts);
            // Reject an accidental physical endpoint before the worker can open one.
            if (configuration.Inputs.Any(input => input.DeviceId != "external" && input.DeviceId != "auralis-smoke-missing-input") ||
                configuration.Outputs.Any(output => output.DeviceId != "external") || configuration.Network.Enabled)
                throw new InvalidOperationException("The smoke test must never open physical audio or network devices.");
            if (rejectAll || connectionState == 2 || configuration.Inputs[0].Name == "auralis-smoke-rejected")
                throw new InvalidOperationException("Injected audio-device configuration failure");
            Volatile.Write(ref suppliedChannels, configuration.ChannelsPerStrip);
        }
        void SupplyConstants(IReadOnlyDictionary<string, float[]> buffers, int frames)
        {
            int channels = Volatile.Read(ref suppliedChannels);
            buffers["in-1"].AsSpan(0, frames * channels).Fill(.2f);
            buffers["in-2"].AsSpan(0, frames * channels).Fill(.1f);
        }
        void ObserveOutput(IReadOnlyDictionary<string, float[]> buffers, int frames)
        {
            if (frames == 0) return;
            var output = buffers["out-1"];
            Interlocked.Exchange(ref observedLeft, BitConverter.DoubleToInt64Bits(output[0]));
            Interlocked.Exchange(ref observedRight, BitConverter.DoubleToInt64Bits(output[1]));
            Interlocked.Increment(ref observedBlocks);
        }
        async Task SignalAsync(double expectedLeft, double? expectedRight = null)
        {
            long before = Interlocked.Read(ref observedBlocks);
            var end = DateTime.UtcNow.AddSeconds(5);
            do
            {
                await Task.Delay(10);
                double left = BitConverter.Int64BitsToDouble(Interlocked.Read(ref observedLeft));
                double right = BitConverter.Int64BitsToDouble(Interlocked.Read(ref observedRight));
                if (Interlocked.Read(ref observedBlocks) > before && Math.Abs(left - expectedLeft) < .00005 &&
                    Math.Abs(right - (expectedRight ?? expectedLeft)) < .00005) { checks++; return; }
                if (DateTime.UtcNow >= end) throw new InvalidOperationException($"Hot configuration signal: expected {expectedLeft}/{expectedRight ?? expectedLeft}, observed {left}/{right}. {_notice.Text}");
            } while (true);
        }
        async Task ApplyAsync() { ConfigurationChanged(); await ConfigurationApplies.DrainAsync(); }
        _engine.ConfigurationValidating += ValidateSoftwareOnly; _engine.InputsPreparing += SupplyConstants; _engine.OutputsProcessed += ObserveOutput;
        _softwareEngineSmokeTesting = true;
        try
        {
            var next = MixerConfiguration.CreateDefault(2, 2);
            foreach (var input in next.Inputs) input.DeviceId = "external";
            foreach (var output in next.Outputs) { output.DeviceId = "external"; output.Exclusive = false; output.Limiter = false; output.PeakLimiter.Enabled = false; }
            foreach (var effect in next.Effects) effect.Enabled = false;
            foreach (var route in next.Routes) route.Enabled = route.InputId == "in-1" && route.OutputId == "out-1";
            next.Inputs[0].DeviceId = "auralis-smoke-missing-input";
            _configuration = next; RebuildMixer();
            await StartEngineOnLaunchAsync();
            Check(!_engine.GetStatus().IsRunning && _notice.Text.Contains("找不到输入"), "Missing startup input did not report the concrete failure: " + _notice.Text);
            Input("in-1").DeviceId = "external"; await ApplyAsync(); await SignalAsync(.2);
            Check(_engine.GetStatus().IsRunning, "Correcting the missing input did not automatically start the engine.");
            int liveStarts = starts;

            Input("in-1").GainDb = -6.0206f; await ApplyAsync(); await SignalAsync(.1);
            Output("out-1").GainDb = -6.0206f; await ApplyAsync(); await SignalAsync(.05);
            Input("in-1").Muted = true; await ApplyAsync(); await SignalAsync(0);
            Input("in-1").Muted = false; Input("in-1").GainDb = 0; Output("out-1").GainDb = 0;
            Route("in-2", "out-1").Enabled = true; Input("in-2").Solo = true; await ApplyAsync(); await SignalAsync(.1);
            Input("in-2").Solo = false; await ApplyAsync(); await SignalAsync(.3);
            Route("in-1", "out-1").Enabled = false; Route("in-2", "out-1").GainDb = -6.0206f; await ApplyAsync(); await SignalAsync(.05);
            Input("in-2").Pan = 1; await ApplyAsync(); await SignalAsync(0, .05);
            Output("out-1").Muted = true; await ApplyAsync(); await SignalAsync(0);
            Output("out-1").Muted = false; Input("in-2").Pan = 0; await ApplyAsync(); await SignalAsync(.05);
            var replacement = _configuration.Clone(); replacement.Inputs[1].GainDb = -6.0206f; ApplyExternalConfiguration(replacement);
            await ConfigurationApplies.DrainAsync(); await SignalAsync(.025);
            Input("in-2").GainDb = 0; await ApplyAsync(); await SignalAsync(.05);
            Check(starts == liveStarts, "A gain, route, pan, mute or solo update reopened the audio engine.");

            await ApplyDeviceFormatAsync(384000, 8); await SignalAsync(.05);
            Check(_engine.GetConfiguration() is { SampleRate: 384000, ChannelsPerStrip: 8 }, "Automatic format reconnection failed.");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transition = ExecuteAudioTransitionAsync(() => { entered.TrySetResult(); return release.Task; });
            await entered.Task;
            for (int index = 0; index < 40; index++) { Input("in-2").GainDb = -index * .25f; ConfigurationChanged(); }
            Input("in-2").GainDb = -6.0206f; ConfigurationChanged(); release.TrySetResult();
            await transition; await ConfigurationApplies.DrainAsync(); await SignalAsync(.025);
            Check(Math.Abs(_engine.GetConfiguration()!.Inputs[1].GainDb + 6.0206f) < .00001, "An edit arriving during a reconnection was lost.");

            _configuration.SampleRate = 192000; Input("in-1").Name = "auralis-smoke-rejected"; await ApplyAsync();
            Check(_engine.GetStatus().IsRunning && _configuration.SampleRate == 384000 && _notice.Text.Contains("已恢复原音频设置"), "A rejected new format did not restore the last working configuration.");
            await SignalAsync(.025);
            rejectAll = true; _configuration.SampleRate = 192000; await ApplyAsync();
            Check(!_engine.GetStatus().IsRunning && _configuration.SampleRate == 192000 && _notice.Text.Contains("恢复原设置失败"), "Recovery failure did not preserve the editable request and both failure reasons.");
            rejectAll = false; await ApplyAsync(); await SignalAsync(.025);
            Check(_engine.GetStatus().IsRunning, "A valid edit after two failures did not resume audio.");

            bool transitionRejected = false, rollbackAtStoppedBoundary = false;
            try
            {
                await ExecuteAudioTransitionAsync(() => { connectionState = 2; return Task.CompletedTask; }, () =>
                {
                    rollbackAtStoppedBoundary = !_engine.GetStatus().IsRunning; connectionState = 1; return Task.CompletedTask;
                });
            }
            catch (InvalidOperationException) { transitionRejected = true; }
            Check(transitionRejected && rollbackAtStoppedBoundary && connectionState == 1, "A provider mutation was not undone after a later engine-start failure.");
            Check(_engine.GetStatus().IsRunning && _notice.Text.Contains("已恢复原音频设置"), "A provider rollback did not resume the known-good engine.");
            await SignalAsync(.025);

            entered = new(TaskCreationOptions.RunContinuationsAsynchronously); release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            transition = ExecuteAudioTransitionAsync(() => { entered.TrySetResult(); return release.Task; }); await entered.Task;
            _closing = true; var draining = WaitForPendingConfigurationAsync();
            Check(!draining.IsCompleted, "Shutdown overtook an active audio transition.");
            release.TrySetResult(); await transition; await draining;
            Check(!_engine.GetStatus().IsRunning, "A completed shutdown restarted the audio worker.");
            Console.WriteLine($"Hot configuration desktop verification: {checks} passed, 0 failed; external buffers only, no audio endpoints opened.");
        }
        finally
        {
            _engineRequested = false; await _engine.StopAsync();
            _engine.ConfigurationValidating -= ValidateSoftwareOnly; _engine.InputsPreparing -= SupplyConstants; _engine.OutputsProcessed -= ObserveOutput;
            _softwareEngineSmokeTesting = false; _closing = originalClosing; _configuration = original; _lastAppliedConfiguration = null;
            _saveTimer.Stop(); _dirty = false; _running = false; _busy = false; RebuildMixer(); RefreshReplacedConfiguration();
        }
    }
}
