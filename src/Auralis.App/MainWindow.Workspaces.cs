using System.Windows;
using System.Windows.Controls;
using Auralis.App.Workspaces;
using Auralis.Core;
using Auralis.Core.Media;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private readonly AudioMediaSession _media = new();
    private readonly Dictionary<string, UIElement> _functionalPages = [];
    private readonly List<IDisposable> _workspaceLifetimes = [];

    private void AddFunctionalNavigation(Panel rail)
    {
        AddNavigation(rail, "effects", "音效");
        AddNavigation(rail, "apps", "应用");
        AddNavigation(rail, "media", "录放");
        AddNavigation(rail, "asio", "ASIO");
    }

    private bool SwitchFunctionalWorkspace(string key)
    {
        if (!_functionalPages.TryGetValue(key, out var page))
        {
            page = key switch
            {
                "effects" => BuildEffectsWorkspace(),
                "media" => new MediaWorkspace(_media, () => _configuration),
                "asio" => new AsioWorkspace(_engine, () => _configuration, ExecuteAudioTransitionAsync),
                "apps" => new ApplicationMixerWorkspace(),
                _ => null
            };
            if (page is null) return false;
            if (page is IDisposable lifetime) _workspaceLifetimes.Add(lifetime);
            _functionalPages[key] = page;
        }
        if (key == "effects") RefreshEffectsWorkspace();
        if (page is AsioWorkspace asio) asio.Refresh();
        _workspace.Content = page; return true;
    }

    private void OnWorkspaceConfigurationChanged() { RefreshConsoleControls(); ConfigurationChanged(); }

    private void RefreshConsoleControls()
    {
        var previous = _rebuilding; _rebuilding = true;
        try { foreach (var refresh in _controlRefreshers) refresh(); SynchronizeSends(); }
        finally { _rebuilding = previous; }
    }

    private void ConnectAudioServices()
    {
        _engine.InputsPreparing += PrepareExternalInputs;
        _engine.OutputsProcessed += SubmitExternalOutputs;
        _media.Configure(_configuration.SampleRate, _configuration.ChannelsPerStrip, _configuration.BlockSize);
    }

    private void PrepareExternalInputs(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        _media.ProcessInputs(buffers, frames);
    }

    private void SubmitExternalOutputs(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        _media.ProcessOutputs(buffers, frames);
    }

    private async Task<string?> PrepareServiceFormatsAsync(MixerConfiguration next)
    {
        if (_functionalPages.TryGetValue("asio", out var page) && page is AsioWorkspace asio)
            await asio.ReconfigureForEngineAsync(next);
        return await _media.ReconfigureAsync(next.SampleRate, next.ChannelsPerStrip, next.BlockSize);
    }

    private async Task DisposeServicesAsync()
    {
        foreach (var lifetime in _workspaceLifetimes) lifetime.Dispose();
        _workspaceLifetimes.Clear();
        _engine.InputsPreparing -= PrepareExternalInputs; _engine.OutputsProcessed -= SubmitExternalOutputs;
        await _media.StopRecordingAsync();
        _media.Dispose();
    }

    private void RefreshReplacedConfiguration()
    {
        RefreshBusDependentWorkspaces();
        RefreshDeviceSettingsFromConfiguration();
    }

    private void RefreshBusDependentWorkspaces()
    {
        if (_functionalPages.TryGetValue("media", out var media) && media is MediaWorkspace transport) transport.RefreshFromConfiguration();
        RefreshEffectsWorkspace();
    }

    private TopologyPage? _pollingTopology;

    private void UpdateWorkspacePolling()
    {
        bool live = _presenting && IsActive && !_smokeTesting && _workspace.Content is TopologyPage;
        _engine.MonitorSends(live);
        var topology = _workspace.Content as TopologyPage;
        if (!ReferenceEquals(topology, _pollingTopology)) _pollingTopology?.SetLive(false);
        _pollingTopology = topology;
        topology?.SetLive(live);
        foreach (var page in _functionalPages.Values)
        {
            var visible = _presenting && ReferenceEquals(page, _workspace.Content);
            switch (page)
            {
                case AsioWorkspace asio: asio.SetPolling(visible); break;
                case ApplicationMixerWorkspace apps: apps.SetPolling(visible); break;
                case MediaWorkspace media: media.SetPolling(visible); break;
            }
        }
    }

    private static bool SameUiTopology(MixerConfiguration left, MixerConfiguration right) =>
        left.SampleRate == right.SampleRate && left.BlockSize == right.BlockSize && left.ChannelsPerStrip == right.ChannelsPerStrip &&
        left.Inputs.Select(input => (input.Id, input.DeviceId)).SequenceEqual(right.Inputs.Select(input => (input.Id, input.DeviceId))) &&
        left.Outputs.Select(bus => (bus.Id, bus.DeviceId, bus.Exclusive)).SequenceEqual(right.Outputs.Select(bus => (bus.Id, bus.DeviceId, bus.Exclusive)));
}
