using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim _engineTransitions = new(1, 1);
    private CoalescingAsyncQueue<PendingAudioConfiguration>? _configurationApplies;
    private MixerConfiguration? _lastAppliedConfiguration;
    private long _configurationGeneration;
    private bool _engineRequested;
    private bool _softwareEngineSmokeTesting;
    private bool AudioConfigurationSuppressed => _smokeTesting && !_softwareEngineSmokeTesting;

    private CoalescingAsyncQueue<PendingAudioConfiguration> ConfigurationApplies => _configurationApplies ??= new(
        ApplyQueuedConfigurationAsync, error => ShowNotice("应用音频设置失败：" + error.Message, true), TimeSpan.FromMilliseconds(120));

    /// <summary>Invoked after the normal window is loaded; smoke/diagnostic windows never open audio clients.</summary>
    private async Task StartEngineOnLaunchAsync()
    {
        await StartEngineWithDriverRecoveryAsync(restart: false);
    }

    private async Task StartEngineWithoutDriverRecoveryAsync()
    {
        if (_closing || AudioConfigurationSuppressed) return;
        _engineRequested = true; QueueConfigurationApply();
        await ConfigurationApplies.DrainAsync();
    }

    private void QueueConfigurationApply()
    {
        if (_closing || AudioConfigurationSuppressed || _driverRecoveryInProgress || _driverRecoveryBlocked) return;
        var generation = ++_configurationGeneration;
        if (!_engineRequested && !_engine.GetStatus().IsRunning) return;
        var next = _configuration.Clone();
        // Faders, processors and sends retain their audio-block-boundary update path.
        // Device reconnections are reserved for topology changes, never each fader event.
        if (!_busy && _configurationApplies?.IsRunning != true && _engine.GetStatus().IsRunning &&
            !_engine.RequiresDeviceReopen(next) && _network.IsConfigurationCurrent(next.Network, next.SampleRate, next.ChannelsPerStrip))
        {
            try { _engine.UpdateConfiguration(next); _lastAppliedConfiguration = next; }
            catch (Exception error) { ShowNotice("应用调节失败：" + error.Message, true); }
            return;
        }
        _ = ConfigurationApplies.Enqueue(new(next, generation));
    }

    private async Task ApplyQueuedConfigurationAsync(PendingAudioConfiguration pending)
    {
        await _engineTransitions.WaitAsync();
        try
        {
            if (_closing || !_engineRequested || pending.Generation != _configurationGeneration) return;
            var next = pending.Configuration; next.Validate();
            if (_engine.GetStatus().IsRunning && !_engine.RequiresDeviceReopen(next))
            {
                _busy = true; UpdateActions();
                try
                {
                    await _network.ApplyConfigurationAsync(next.Network, next.SampleRate, next.ChannelsPerStrip);
                    _engine.UpdateConfiguration(next); _lastAppliedConfiguration = next.Clone();
                }
                catch (Exception error) { await RestoreAfterConfigurationFailureAsync(error, _lastAppliedConfiguration, pending.Generation); }
                finally { _running = _engine.GetStatus().IsRunning; _busy = false; UpdateActions(); }
                return;
            }
            await ReplaceEngineConfigurationAsync(next, pending.Generation);
        }
        finally { _engineTransitions.Release(); }
    }

    private async Task ReplaceEngineConfigurationAsync(MixerConfiguration next, long generation, Func<Task>? mutation = null, bool propagateFailure = false, Func<Task>? rollback = null)
    {
        var previous = _lastAppliedConfiguration?.Clone();
        bool mutationStarted = false;
        _busy = true; _status.Text = _engine.GetStatus().IsRunning ? "正在应用音频设置…" : "正在启动音频引擎…"; UpdateActions();
        try
        {
            await _engine.StopAsync(); _running = false;
            if (_closing) return;
            if (mutation is not null) { mutationStarted = true; await mutation(); }
            var notification = await PrepareServiceFormatsAsync(next);
            if (_closing || !_engineRequested) return;
            await _engine.StartAsync(next);
            _lastAppliedConfiguration = next.Clone(); _running = true;
            _status.Text = "●  音频引擎运行中"; _status.Foreground = Teal;
            if (notification is not null) ShowNotice(notification);
            else ShowNotice("音频设置已应用。");
        }
        catch (Exception error)
        {
            Exception failure = error;
            if (mutationStarted && rollback is not null && !_closing)
            {
                try { await _engine.StopAsync(); await rollback(); }
                catch (Exception rollbackError) { failure = new AggregateException("音频连接修改失败，恢复原连接也失败。", error, rollbackError); }
            }
            await RestoreAfterConfigurationFailureAsync(failure, previous, generation);
            if (propagateFailure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        finally { _running = _engine.GetStatus().IsRunning; _busy = false; UpdateActions(); }
    }

    private async Task RestoreAfterConfigurationFailureAsync(Exception error, MixerConfiguration? previous, long generation)
    {
        var message = "音频设置未能应用：" + error.Message;
        if (previous is not null && !_closing && _engineRequested)
        {
            try
            {
                // Rebuild all providers with the same known-good snapshot before clients resume.
                await _engine.StopAsync();
                await PrepareServiceFormatsAsync(previous);
                if (!_closing && _engineRequested) await _engine.StartAsync(previous);
                _lastAppliedConfiguration = previous.Clone();
                if (generation == _configurationGeneration)
                {
                    _configuration = previous.Clone(); RebuildMixer(); RefreshReplacedConfiguration();
                    if (!_smokeTesting) { _dirty = true; _saveTimer.Stop(); _saveTimer.Start(); }
                }
                message += "；已恢复原音频设置。";
            }
            catch (Exception restoreError) { message += "；恢复原设置失败：" + restoreError.Message; }
        }
        _running = _engine.GetStatus().IsRunning;
        _status.Text = _running ? "●  音频引擎运行中" : "音频引擎未运行"; _status.Foreground = _running ? Teal : Amber;
        ShowNotice(message, true); UpdateActions();
    }

    /// <summary>One serialized stop/mutate/resume boundary for ASIO clocks and external native sessions.</summary>
    private async Task ExecuteAudioTransitionAsync(Func<Task> mutation, Func<Task>? rollback = null)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (_closing || AudioConfigurationSuppressed || _driverRecoveryInProgress || _driverRecoveryBlocked) return;
        await ConfigurationApplies.DrainAsync();
        await _engineTransitions.WaitAsync();
        try
        {
            if (_closing) return;
            // A disconnected device can be corrected here even after a previous start failed.
            _engineRequested = true;
            await ReplaceEngineConfigurationAsync(_configuration.Clone(), _configurationGeneration, mutation, propagateFailure: true, rollback: rollback);
        }
        finally { _engineTransitions.Release(); }
    }

    private async Task RestartEngineAsync()
    {
        try { await StartEngineWithDriverRecoveryAsync(restart: true); }
        catch { /* The transition reports the concrete failure and any recovery result. */ }
    }

    private async Task ApplyDeviceFormatAsync(int rate, int channels)
    {
        if (_closing || AudioConfigurationSuppressed) return;
        var next = _configuration.Clone(); next.SampleRate = rate; AudioChannelLayout.ChangeChannelCount(next, channels); next.Validate();
        _configuration = next; RebuildMixer(); RefreshReplacedConfiguration(); ConfigurationChanged();
        await ConfigurationApplies.DrainAsync();
    }

    private async Task StopEngineByRequestAsync()
    {
        _engineRequested = false;
        await (_configurationApplies?.DrainAsync() ?? Task.CompletedTask);
        await _engineTransitions.WaitAsync();
        try { await _engine.StopAsync(); _running = false; _status.Text = "音频引擎已停止"; _status.Foreground = Muted; }
        finally { _engineTransitions.Release(); UpdateActions(); }
    }

    private async Task WaitForPendingConfigurationAsync()
    {
        if (_closing) { _engineRequested = false; if (_configurationApplies is not null) await _configurationApplies.CompleteAsync(); }
        else if (_configurationApplies is not null) await _configurationApplies.DrainAsync();
        await _engineTransitions.WaitAsync(); _engineTransitions.Release();
    }

    private sealed record PendingAudioConfiguration(MixerConfiguration Configuration, long Generation);
}
