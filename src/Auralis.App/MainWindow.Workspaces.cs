using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Auralis.App.Workspaces;
using Auralis.Core;
using Auralis.Core.Control;
using Auralis.Core.Media;
using Auralis.Core.Network;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private readonly AudioMediaSession _media = new();
    private readonly VbanService _network = new();
    private readonly Dictionary<string, UIElement> _functionalPages = [];
    private readonly List<IDisposable> _workspaceLifetimes = [];
    private static string SnapshotDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis", "Snapshots");

    private void AddFunctionalNavigation(Panel rail)
    {
        AddNavigation(rail, "channels", "声道");
        AddNavigation(rail, "effects", "音效");
        rail.Children.Add(Studio.Divider());
        AddNavigation(rail, "apps", "应用");
        AddNavigation(rail, "media", "录放");
        AddNavigation(rail, "scenes", "场景");
        rail.Children.Add(Studio.Divider());
        AddNavigation(rail, "network", "网络");
        AddNavigation(rail, "asio", "ASIO");
        AddNavigation(rail, "control", "控制");
    }

    private bool SwitchFunctionalWorkspace(string key)
    {
        if (!_functionalPages.TryGetValue(key, out var page))
        {
            page = key switch
            {
                "channels" => new ChannelRoutingWorkspace(() => _configuration, OnWorkspaceConfigurationChanged, BusDescription),
                "effects" => BuildEffectsWorkspace(),
                "media" => new MediaWorkspace(_media, () => _configuration),
                "network" => new NetworkWorkspace(_network, () => _configuration, network => { _configuration.Network = network; ConfigurationChanged(); }),
                "asio" => new AsioWorkspace(_engine, () => _configuration, ExecuteAudioTransitionAsync),
                "control" => new ControlWorkspace(_engine, () => _configuration, ApplyExternalConfiguration, HandleExternalControlAsync),
                "apps" => new ApplicationMixerWorkspace(),
                "scenes" => BuildScenesWorkspace(),
                _ => null
            };
            if (page is null) return false;
            if (page is IDisposable lifetime) _workspaceLifetimes.Add(lifetime);
            _functionalPages[key] = page;
        }
        if (key == "effects") RefreshEffectsWorkspace();
        if (page is ChannelRoutingWorkspace channels) channels.Refresh();
        if (page is AsioWorkspace asio) asio.Refresh();
        if (page is ControlWorkspace controls) controls.AttachToWindow(this);
        if (key == "scenes") { page = BuildScenesWorkspace(); _functionalPages[key] = page; }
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
        _network.RemoteMacroReceived += OnRemoteMacro;
        _network.RemoteMidiReceived += OnRemoteMidi;
        _network.RemoteControlReset += OnRemoteControlReset;
        _media.Configure(_configuration.SampleRate, _configuration.ChannelsPerStrip, _configuration.BlockSize);
    }

    private void PrepareExternalInputs(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        _media.ProcessInputs(buffers, frames);
        foreach (var pair in buffers) _network.MixInput(pair.Key, pair.Value, frames);
    }

    private void SubmitExternalOutputs(IReadOnlyDictionary<string, float[]> buffers, int frames)
    {
        _media.ProcessOutputs(buffers, frames);
        foreach (var pair in buffers) _network.SubmitBus(pair.Key, pair.Value, frames);
    }

    private async Task<string?> PrepareServiceFormatsAsync(MixerConfiguration next)
    {
        if (_functionalPages.TryGetValue("asio", out var page) && page is AsioWorkspace asio)
            await asio.ReconfigureForEngineAsync(next);
        await _network.ApplyConfigurationAsync(next.Network, next.SampleRate, next.ChannelsPerStrip);
        return await _media.ReconfigureAsync(next.SampleRate, next.ChannelsPerStrip, next.BlockSize);
    }

    private async Task DisposeServicesAsync()
    {
        foreach (var lifetime in _workspaceLifetimes) lifetime.Dispose();
        _workspaceLifetimes.Clear();
        _engine.InputsPreparing -= PrepareExternalInputs; _engine.OutputsProcessed -= SubmitExternalOutputs;
        _network.RemoteMacroReceived -= OnRemoteMacro; _network.RemoteMidiReceived -= OnRemoteMidi;
        _network.RemoteControlReset -= OnRemoteControlReset;
        await _network.StopAsync(); await _media.StopRecordingAsync();
        _network.Dispose(); _media.Dispose();
    }

    private ControlWorkspace EnsureControlWorkspace()
    {
        if (_functionalPages.TryGetValue("control", out var page)) { var existing = (ControlWorkspace)page; existing.AttachToWindow(this); return existing; }
        var control = new ControlWorkspace(_engine, () => _configuration, ApplyExternalConfiguration, HandleExternalControlAsync);
        _functionalPages["control"] = control; _workspaceLifetimes.Add(control); control.AttachToWindow(this); return control;
    }

    private void OnRemoteControlReset()
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() => { if (_functionalPages.TryGetValue("control", out var page) && page is ControlWorkspace control) control.ReleaseRemoteMidi(); });
    }

    private void OnRemoteMacro(VbanRemoteMacro command)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(async () => { if (_closing) return; try { await EnsureControlWorkspace().ExecuteRemoteMacroAsync(command.MacroId, command.NormalizedValue); } catch (Exception ex) { ShowNotice("远程宏失败：" + ex.Message, true); } });
    }

    private void OnRemoteMidi(MidiMessage message)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() => { if (!_closing) EnsureControlWorkspace().ProcessRemoteMidi(message); });
    }

    private async Task HandleExternalControlAsync(ExternalControlRequest request)
    {
        switch (request.Kind)
        {
            case ControlActionKind.EngineStart: await RestartEngineAsync(); if (!_running) throw new InvalidOperationException(_notice.Text); break;
            case ControlActionKind.EngineStop: await StopEngineByRequestAsync(); break;
            case ControlActionKind.RecallSnapshot: RecallSnapshot(request.TargetId); break;
            case ControlActionKind.PlayerPlay: _media.Player.Play(); break;
            case ControlActionKind.PlayerPause: _media.Player.Pause(); break;
            case ControlActionKind.PlayerStop: _media.Player.Stop(); break;
            case ControlActionKind.RecorderStart:
                if (!_running) throw new InvalidOperationException("请先启动引擎，再通过宏开始录音。");
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Auralis"); Directory.CreateDirectory(folder);
                string[] selected = string.IsNullOrWhiteSpace(request.TargetId) ? _configuration.Outputs.Where(bus => bus.DeviceId is not null).Select(bus => bus.Id).ToArray() : [request.TargetId];
                if (selected.Length == 0 || selected.Any(id => !_configuration.Outputs.Any(bus => bus.Id == id))) throw new InvalidOperationException("录音宏需要有效总线 ID，或至少一个启用的输出总线。");
                await _media.StartRecordingAsync(Path.Combine(folder, $"Recording-{DateTime.Now:yyyyMMdd-HHmmss-fff}.wav"), selected); break;
            case ControlActionKind.RecorderStop: await _media.StopRecordingAsync(); break;
            default: throw new InvalidOperationException("此控制操作不受支持。");
        }
    }

    private UIElement BuildScenesWorkspace()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 14, 18, 16) };
        stack.Children.Add(Studio.PageHeader("场景库", "把当前的路由、设备格式和音效保存为可随时载入的快照。"));
        var form = new StackPanel();
        form.Children.Add(Studio.Label("新建场景", 15, strong: true));
        var create = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var name = new TextBox { Text = "工作场景", Margin = new Thickness(0, 0, 8, 0), ToolTip = "场景名称" };
        System.Windows.Automation.AutomationProperties.SetName(name, "新场景名称");
        var capture = Studio.ActionButton("save", "保存当前场景");
        capture.Click += (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(name.Text)) { name.Focus(); ShowNotice("请填写场景名称。", true); return; }
                Directory.CreateDirectory(SnapshotDirectory);
                var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
                ProfileStore.Export(_configuration, Path.Combine(SnapshotDirectory, id + ".json"));
                File.WriteAllText(Path.Combine(SnapshotDirectory, id + ".name"), name.Text.Trim());
                _functionalPages.Remove("scenes"); SwitchWorkspace("scenes"); ShowNotice("已保存场景快照。");
            }
            catch (Exception ex) { ShowNotice(ex.Message, true); }
        };
        DockPanel.SetDock(capture, Dock.Right); create.Children.Add(capture); create.Children.Add(name);
        form.Children.Add(create); stack.Children.Add(Studio.Card(form));
        var files = Directory.Exists(SnapshotDirectory) ? Directory.GetFiles(SnapshotDirectory, "*.json").OrderDescending().ToArray() : Array.Empty<string>();
        var previous = Studio.Label($"已保存   {files.Length}", 14, strong: true);
        previous.Margin = new Thickness(0, 22, 0, 12); stack.Children.Add(previous);
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            var row = new DockPanel();
            var recall = Button("载入"); recall.Click += (_, _) => { try { RecallSnapshot(id); } catch (Exception ex) { ShowNotice(ex.Message, true); } };
            DockPanel.SetDock(recall, Dock.Right); row.Children.Add(recall);
            var copy = Button("复制 ID"); copy.Margin = new Thickness(0, 0, 8, 0); copy.ToolTip = $"用于宏调用：{id}";
            copy.Click += (_, _) => { try { Clipboard.SetText(id); ShowNotice("已复制场景 ID。"); } catch (Exception ex) { ShowNotice(ex.Message, true); } };
            DockPanel.SetDock(copy, Dock.Right); row.Children.Add(copy);
            var labels = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            var label = Studio.Label(SnapshotName(id), 14, strong: true); label.ToolTip = label.Text; labels.Children.Add(label);
            labels.Children.Add(Studio.Label(File.GetLastWriteTime(file).ToString("yyyy-MM-dd   HH:mm"), 12, Muted)); row.Children.Add(labels);
            var card = Studio.Card(row, 12); card.Margin = new Thickness(0, 0, 0, 8); stack.Children.Add(card);
        }
        if (files.Length == 0) stack.Children.Add(Paragraph("这里还没有快照。当前混音会自动保存，想保留多个版本时可以新建场景。", 13));
        return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private static string SnapshotName(string id)
    {
        try
        {
            var file = Path.Combine(SnapshotDirectory, id + ".name");
            if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } name) return name;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return id;
    }

    private void RecallSnapshot(string id)
    {
        if (!Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,128}$")) throw new InvalidDataException("场景 ID 只能包含字母、数字、下划线和连字符。");
        var next = ProfileStore.Import(Path.Combine(SnapshotDirectory, id + ".json"));
        ApplyExternalConfiguration(next); RefreshReplacedConfiguration(); _sceneName.Text = SnapshotName(id); ShowNotice("已载入场景快照。");
    }

    private void RefreshReplacedConfiguration()
    {
        if (_functionalPages.TryGetValue("control", out var control) && control is ControlWorkspace controls) controls.RefreshFromConfiguration();
        if (_functionalPages.TryGetValue("network", out var network) && network is NetworkWorkspace networking) networking.RefreshFromConfiguration();
        RefreshBusDependentWorkspaces();
        RefreshDeviceSettingsFromConfiguration();
    }

    private void RefreshBusDependentWorkspaces()
    {
        if (_functionalPages.TryGetValue("media", out var media) && media is MediaWorkspace transport) transport.RefreshFromConfiguration();
        if (_functionalPages.TryGetValue("network", out var network) && network is NetworkWorkspace networking) networking.RefreshBusLabels();
        if (_functionalPages.TryGetValue("control", out var control) && control is ControlWorkspace controls) controls.RefreshBusLabels();
        RefreshEffectsWorkspace();
        if (_functionalPages.TryGetValue("channels", out var channels) && channels is ChannelRoutingWorkspace routing) routing.Refresh();
    }

    private void ValidateNetworkConfigurationReplacement(MixerConfiguration next)
    {
        next.Network.Validate(next.Inputs.Select(input => input.Id), next.Outputs.Select(output => output.Id));
    }

    private static bool SameUiTopology(MixerConfiguration left, MixerConfiguration right) =>
        left.SampleRate == right.SampleRate && left.BlockSize == right.BlockSize && left.ChannelsPerStrip == right.ChannelsPerStrip &&
        left.Inputs.Select(input => (input.Id, input.DeviceId)).SequenceEqual(right.Inputs.Select(input => (input.Id, input.DeviceId))) &&
        left.Outputs.Select(bus => (bus.Id, bus.DeviceId, bus.Exclusive)).SequenceEqual(right.Outputs.Select(bus => (bus.Id, bus.DeviceId, bus.Exclusive)));
}
