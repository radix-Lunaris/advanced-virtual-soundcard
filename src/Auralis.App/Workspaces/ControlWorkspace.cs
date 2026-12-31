using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Auralis.Core;
using Auralis.Core.Control;

namespace Auralis.App.Workspaces;

/// <summary>Editor and live host for declarative macros, MIDI mappings and registered global hotkeys.</summary>
public sealed class ControlWorkspace : UserControl, IDisposable
{
    private readonly AudioEngine _engine;
    private readonly Func<MixerConfiguration> _get;
    private readonly Action<MixerConfiguration> _set;
    private readonly Func<ExternalControlRequest, Task>? _external;
    private ControlConfiguration _control;
    private ControlConfiguration _activeControl;
    private readonly ListBox _macroList = new();
    private readonly StackPanel _actions = new(), _mappings = new(), _hotkeys = new(), _feedbackRows = new(), _talkRows = new();
    private readonly TextBox _name = new();
    private readonly CheckBox _macroEnabled = new() { Content = "启用此宏" }, _midiEnabled = new() { Content = "启用 MIDI 输入" }, _hotkeysEnabled = new() { Content = "启用全局快捷键" };
    private readonly ComboBox _devices = new();
    private readonly ComboBox _feedbackDevices = new();
    private readonly CheckBox _feedbackEnabled = new() { Content = "启用 MIDI 状态反馈" };
    private readonly MidiFeedbackRouter _feedbackRouter = new();
    private MidiOutputDevice? _midiOutput;
    private readonly PushToTalkState _talk;
    private readonly Dictionary<string, PushToTalkBinding> _talkHotkeys = new(StringComparer.Ordinal);
    private DateTime _feedbackDue;
    private readonly TextBlock _status = new(), _live = new();
    private readonly record struct QueuedMidi(MidiMessage Message, bool Remote, int Epoch);
    private readonly ConcurrentQueue<QueuedMidi> _inbox = new();
    private readonly Dictionary<string, DateTime> _remoteTalkTimes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expiredRemoteTalk = new(StringComparer.Ordinal);
    private int _remoteEpoch;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private int _pendingExecutions;
    private readonly Dictionary<TextBox, Func<bool>> _editors = [];
    private MidiInputDevice? _midi;
    private MidiMappingRouter? _router;
    private MidiMappingRouter? _remoteRouter;
    private HwndSource? _source;
    private GlobalHotkeyRegistry? _registry;
    private bool _rebuilding, _learning, _disposed, _initialized;
    private int _queued;
    private long _uiDrops;
    private static readonly Brush Quiet = Studio.Soft;
    private static readonly Brush Edge = Studio.Edge;
    private static readonly Brush Recess = Studio.Inset;
    private static readonly Brush Alert = new SolidColorBrush(Color.FromRgb(244, 177, 93));
    private sealed record Choice<T>(T Value, string Label);

    public ControlWorkspace(AudioEngine engine, Func<MixerConfiguration> getConfiguration, Action<MixerConfiguration> setConfiguration, Func<ExternalControlRequest, Task>? externalAction = null)
    {
        _engine = engine; _get = getConfiguration; _set = setConfiguration; _external = externalAction; _talk = new(_get, _set);
        _control = Clone(_get().Control);
        _activeControl = Clone(_control);
        _router = new MidiMappingRouter(_control.MidiBindings);
        _remoteRouter = new MidiMappingRouter(_control.MidiBindings);
        Content = Build();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => DrainMidi(), Dispatcher);
        _timer.Start();
        Loaded += OnLoaded;
        RefreshDevices(); RefreshMacros();
    }

    private UIElement Build()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 12) };
        var apply = Button("应用控制配置", () => { Save(); ActivateInputs(); });
        root.Children.Add(Studio.PageHeader("控制与自动化", "用 MIDI 或快捷键触发一组操作。", apply));
        var statusFrame = new Border { BorderBrush = Edge, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 9, 0, 0), Margin = new Thickness(0, 12, 0, 0), Child = _status };
        _status.Text = "控制输入默认关闭。编辑后应用配置；手动执行宏立即作用于当前混音。"; _status.Foreground = Quiet; _status.TextWrapping = TextWrapping.Wrap; DockPanel.SetDock(statusFrame, Dock.Bottom); root.Children.Add(statusFrame);
        var grid = new Grid(); grid.ColumnDefinitions.Add(new() { Width = new GridLength(186) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(12) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var sidebar = new StackPanel();
        grid.Children.Add(Studio.Card(new ScrollViewer { Content = sidebar, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, 10));
        var sideButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) }; sideButtons.Children.Add(Button("新建宏", AddMacro)); sideButtons.Children.Add(Button("删除", DeleteMacro)); sidebar.Children.Add(sideButtons);
        _macroList.Height = 142; sidebar.Children.Add(_macroList);
        var inputs = new StackPanel { Margin = new Thickness(0, 18, 0, 0) }; sidebar.Children.Add(inputs);
        inputs.Children.Add(Text("MIDI 设备", 14, FontWeights.SemiBold)); inputs.Children.Add(_midiEnabled); _midiEnabled.IsChecked = _control.MidiEnabled;
        _devices.Margin = new Thickness(0, 4, 0, 6); inputs.Children.Add(_devices); inputs.Children.Add(Button("刷新设备", RefreshDevices));
        _live.Text = "尚未打开 MIDI 输入"; _live.Foreground = Quiet; _live.TextWrapping = TextWrapping.Wrap; _live.FontSize = 11; _live.Margin = new Thickness(0, 10, 0, 12); inputs.Children.Add(_live);
        _hotkeysEnabled.IsChecked = _control.HotkeysEnabled; inputs.Children.Add(_hotkeysEnabled); inputs.Children.Add(Text("快捷键在其他应用获得焦点时仍有效。", 11, null, Quiet));
        _feedbackEnabled.IsChecked = _control.Feedback.Enabled; inputs.Children.Add(_feedbackEnabled); _feedbackDevices.Margin = new Thickness(0, 4, 0, 6); inputs.Children.Add(_feedbackDevices); inputs.Children.Add(Button("发送当前状态", () => SendFeedback(true)));
        _macroList.Background = Recess; _macroList.Foreground = Brushes.WhiteSmoke; _macroList.BorderBrush = Edge; _macroList.DisplayMemberPath = "Name"; _macroList.SelectionChanged += (_, _) => RenderSelected();
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }; var editor = Studio.Card(scroll, 12); Grid.SetColumn(editor, 2); grid.Children.Add(editor);
        var body = new StackPanel { Margin = new Thickness(0, 0, 8, 0) }; scroll.Content = body;
        var nameRow = new DockPanel(); var run = Button("执行宏", () => _ = ExecuteAsync(Selected?.Id)); DockPanel.SetDock(run, Dock.Right); nameRow.Children.Add(run); _macroEnabled.Margin = new Thickness(12, 0, 14, 0); DockPanel.SetDock(_macroEnabled, Dock.Right); nameRow.Children.Add(_macroEnabled); nameRow.Children.Add(_name); body.Children.Add(nameRow);
        _name.TextChanged += (_, _) => { if (!_rebuilding && Selected is { } macro) macro.Name = _name.Text; };
        _name.LostKeyboardFocus += (_, _) => { if (!_rebuilding) RefreshMacroNames(); }; _macroEnabled.Click += (_, _) => { if (Selected is { } macro) macro.Enabled = _macroEnabled.IsChecked == true; };
        body.Children.Add(Section("宏操作", "按顺序执行；输入、输出和路由参数在一份配置中提交。", "添加操作", AddAction)); body.Children.Add(_actions);
        body.Children.Add(Section("MIDI 映射", "CC 支持连续增益；按钮使用按下/释放边沿，避免重复切换。", "添加映射", AddMapping));
        var learn = Button("学习下一条 MIDI 消息", () => { if (_midi is null) throw new InvalidOperationException("请先启用 MIDI 并应用设备配置。"); if (Selected is null) throw new InvalidOperationException("请先选择一个宏。"); _learning = true; Status("等待 MIDI CC 或音符消息；学习时不执行该消息。"); }); body.Children.Add(learn); body.Children.Add(_mappings);
        body.Children.Add(Section("全局快捷键", "同一个组合只能分配给一个宏；被其他应用占用时会显示错误。", "添加快捷键", AddHotkey)); body.Children.Add(_hotkeys);
        body.Children.Add(Section("按住说话", "按住时临时取消静音；全部释放后恢复此前状态。键盘释放检测约 33 ms。", "添加按住说话", AddTalk)); body.Children.Add(_talkRows);
        body.Children.Add(Section("MIDI 状态反馈", "将实际增益与开关状态发送至控制器；仅发送变化，最多每秒 30 次。", "添加反馈", AddFeedback)); body.Children.Add(_feedbackRows);
        root.Children.Add(grid); return root;
    }

    private MacroDefinition? Selected => _macroList.SelectedItem as MacroDefinition;
    /// <summary>Re-label current draft targets without replacing unsaved macros or active native inputs.</summary>
    public void RefreshBusLabels() { ObjectDisposedException.ThrowIf(_disposed, this); Dispatcher.VerifyAccess(); RenderSelected(); }
    /// <summary>Call after replacing a scene/profile, rather than after individual mixer parameter changes.</summary>
    public void RefreshFromConfiguration()
    {
        ObjectDisposedException.ThrowIf(_disposed, this); Dispatcher.VerifyAccess();
        _talk.Clear(false); _remoteTalkTimes.Clear(); _expiredRemoteTalk.Clear(); Interlocked.Increment(ref _remoteEpoch); _control = Clone(_get().Control); _learning = false;
        _midiEnabled.IsChecked = _control.MidiEnabled; _hotkeysEnabled.IsChecked = _control.HotkeysEnabled;
        _feedbackEnabled.IsChecked = _control.Feedback.Enabled;
        RefreshDevices(); RefreshMacros();
        if (_initialized) Safe(ActivateInputs);
    }
    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (Window.GetWindow(this) is { } window) AttachToWindow(window);
    }
    public void AttachToWindow(Window window)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); ArgumentNullException.ThrowIfNull(window); Dispatcher.VerifyAccess();
        var handle = new WindowInteropHelper(window).EnsureHandle();
        if (_source is not null && _source.Handle != handle) throw new InvalidOperationException("控制页面已连接到其他窗口。");
        if (_source is null) { _source = HwndSource.FromHwnd(handle) ?? throw new InvalidOperationException("窗口消息源不可用。"); _source.AddHook(WindowMessage); }
        if (_initialized) return; _initialized = true;
        if (_control.MidiEnabled || _control.HotkeysEnabled || _control.Feedback.Enabled) Safe(ActivateInputs);
    }
    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_registry is not null && _registry.TryGetMacro(message, wParam, out var id))
        {
            handled = true;
            if (id is not null && _talkHotkeys.TryGetValue(id, out var talk)) Safe(() => _talk.Set(id, talk.InputId, true));
            else _ = ExecuteAsync(id, save: false);
        }
        return 0;
    }
    private void Save()
    {
        foreach (var validate in _editors.Values.ToArray()) if (!validate()) throw new InvalidDataException("请修正标红的数值或快捷键。");
        _control.MidiEnabled = _midiEnabled.IsChecked == true; _control.HotkeysEnabled = _hotkeysEnabled.IsChecked == true;
        _control.Feedback.Enabled = _feedbackEnabled.IsChecked == true;
        if (_devices.SelectedItem is MidiInputInfo device) _control.MidiDeviceId = device.Id;
        if (_feedbackDevices.SelectedItem is MidiOutputInfo output) _control.Feedback.DeviceId = output.Id;
        var configuration = _get().Clone(); _control.Validate(configuration); configuration.Control = Clone(_control);
        var macroIds = configuration.Control.Macros.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        configuration.Network.Remote.AllowedMacroIds.RemoveAll(x => !macroIds.Contains(x));
        configuration.Validate(); _set(configuration);
        RefreshMacroNames(); Status("控制配置已应用。");
    }
    private void ActivateInputs()
    {
        _activeControl = Clone(_control);
        _talk.Clear(); _remoteTalkTimes.Clear(); _expiredRemoteTalk.Clear(); Interlocked.Increment(ref _remoteEpoch); _talkHotkeys.Clear(); _midi?.Dispose(); _midi = null; _router = new MidiMappingRouter(_control.MidiBindings); _remoteRouter = new MidiMappingRouter(_control.MidiBindings);
        _midiOutput?.Dispose(); _midiOutput = null; _feedbackRouter.Reset();
        _registry?.Dispose(); _registry = null;
        while (_inbox.TryDequeue(out _)) Interlocked.Decrement(ref _queued);
        if (_control.MidiEnabled)
        {
            _router = new MidiMappingRouter(_control.MidiBindings); _midi = MidiInputDevice.Open(_control.MidiDeviceId); _midi.MessageReceived += QueueMidi;
            _live.Text = "MIDI 输入已打开，等待消息。";
        }
        else _live.Text = "MIDI 输入已关闭";
        if (_control.HotkeysEnabled)
        {
            if (_source is null) throw new InvalidOperationException("窗口句柄尚未准备好，请稍后再次应用配置。");
            var registry = new GlobalHotkeyRegistry(_source.Handle);
            try
            {
                foreach (var hotkey in _control.Hotkeys) registry.Register(hotkey);
                int id = 0xBFFF;
                foreach (var talk in _control.PushToTalkBindings.Where(x => x.Enabled && x.Trigger == PushToTalkTrigger.GlobalHotkey))
                {
                    while (_control.Hotkeys.Any(x => x.Id == id)) id--;
                    string token = "talk:" + talk.Id; registry.Register(new() { Id = id--, MacroId = token, Modifiers = talk.Modifiers, VirtualKey = talk.VirtualKey }); _talkHotkeys[token] = talk;
                }
                _registry = registry;
            }
            catch { registry.Dispose(); throw; }
        }
        if (_control.Feedback.Enabled) { _midiOutput = MidiOutputDevice.Open(_control.Feedback.DeviceId); SendFeedback(true); }
        Status("控制输入已更新；MIDI 和快捷键仅按已保存的映射执行。");
    }
    private void QueueMidi(MidiMessage message)
        => QueueMidi(message, false);
    private void QueueMidi(MidiMessage message, bool remote)
    {
        if (_disposed) return;
        if (Interlocked.Increment(ref _queued) > 256) { Interlocked.Decrement(ref _queued); Interlocked.Increment(ref _uiDrops); return; }
        _inbox.Enqueue(new(message, remote, Volatile.Read(ref _remoteEpoch)));
    }
    private void DrainMidi()
    {
        if (_disposed) return; var continuous = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var pair in _talkHotkeys) if (_talk.IsHeld(pair.Key) && !KeyHeld(pair.Value)) Safe(() => _talk.Release(pair.Key));
        foreach (var pair in _remoteTalkTimes.Where(x => DateTime.UtcNow - x.Value >= TimeSpan.FromSeconds(_activeControl.RemotePushToTalkTimeoutSeconds)).ToArray()) { _remoteTalkTimes.Remove(pair.Key); _expiredRemoteTalk.Add(pair.Key); Safe(() => _talk.Release(pair.Key)); Status("网络按住说话已达到安全时限，已恢复此前静音状态。释放后可重新按下。", true); }
        for (int i = 0; i < 256 && _inbox.TryDequeue(out var queued); i++)
        {
            Interlocked.Decrement(ref _queued);
            if (queued.Remote && queued.Epoch != Volatile.Read(ref _remoteEpoch)) continue;
            var message = queued.Message; var router = queued.Remote ? _remoteRouter : _router;
            _live.Text = $"{(queued.Remote ? "网络 MIDI" : "本地 MIDI")}  通道 {message.Channel:00}  {message.Kind} {message.Number:000} = {message.Value:000}\n丢弃 {(_midi?.DroppedMessages ?? 0) + Interlocked.Read(ref _uiDrops)} 条消息";
            if (_learning)
            {
                _learning = false; if (Selected is { } selected) _control.MidiBindings.Add(new() { Kind = message.Kind == MidiMessageKind.NoteOff ? MidiMessageKind.NoteOn : message.Kind, Channel = message.Channel, Number = message.Number, MacroId = selected.Id, Trigger = message.Kind == MidiMessageKind.ControlChange ? MidiTriggerMode.EveryMessage : MidiTriggerMode.Press });
                RenderMappings(); Status("MIDI 消息已学习；点击应用控制配置启用新映射。"); continue;
            }
            if (router is null) continue;
            foreach (var talk in _activeControl.PushToTalkBindings.Where(x => x.Matches(message)))
            {
                string token = (queued.Remote ? "remoteMidi:" : "localMidi:") + talk.Id + ":" + message.Channel; bool pressed = PushToTalkBinding.IsPressed(message);
                if (queued.Remote)
                {
                    if (pressed) { if (_expiredRemoteTalk.Contains(token)) continue; _remoteTalkTimes.TryAdd(token, DateTime.UtcNow); }
                    else { _remoteTalkTimes.Remove(token); _expiredRemoteTalk.Remove(token); }
                }
                Safe(() => _talk.Set(token, talk.InputId, pressed));
            }
            foreach (var trigger in router.Process(message))
            {
                var macro = _get().Control.Macros.FirstOrDefault(x => x.Id == trigger.MacroId);
                if (macro?.Actions.Any(x => x.UseMidiValue) == true) continuous[trigger.MacroId] = trigger.NormalizedValue;
                else _ = ExecuteAsync(trigger.MacroId, trigger.NormalizedValue, false);
            }
        }
        foreach (var trigger in continuous) _ = ExecuteAsync(trigger.Key, trigger.Value, false);
        if (_midiOutput is not null && DateTime.UtcNow >= _feedbackDue) { _feedbackDue = DateTime.UtcNow.AddMilliseconds(33); Safe(() => SendFeedback()); }
    }
    public Task ExecuteRemoteMacroAsync(string macroId, float? normalizedValue = null) => Dispatcher.CheckAccess() ? ExecuteAsync(macroId, normalizedValue, false) : Dispatcher.InvokeAsync(() => ExecuteAsync(macroId, normalizedValue, false)).Task.Unwrap();
    public void ProcessRemoteMidi(MidiMessage message)
    {
        if (!Enum.IsDefined(message.Kind) || message.Channel is < 1 or > 16 || message.Number is < 0 or > 127 || message.Value is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(message));
        QueueMidi(message, true);
    }
    public void ReleaseRemoteMidi()
    {
        if (_disposed || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(ReleaseRemoteMidi)); return; }
        Interlocked.Increment(ref _remoteEpoch);
        foreach (string token in _remoteTalkTimes.Keys.ToArray()) Safe(() => _talk.Release(token));
        _remoteTalkTimes.Clear(); _expiredRemoteTalk.Clear(); _remoteRouter = new MidiMappingRouter(_activeControl.MidiBindings);
    }
    private static bool KeyHeld(PushToTalkBinding binding) => Down((int)binding.VirtualKey) && (!binding.Modifiers.HasFlag(HotkeyModifiers.Control) || Down(0x11)) && (!binding.Modifiers.HasFlag(HotkeyModifiers.Alt) || Down(0x12)) && (!binding.Modifiers.HasFlag(HotkeyModifiers.Shift) || Down(0x10));
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    private void SendFeedback(bool force = false)
    {
        if (_midiOutput is null) { if (force) throw new InvalidOperationException("请先启用 MIDI 反馈、选择输出设备并应用配置。"); return; }
        try { foreach (var message in _feedbackRouter.Collect(_get(), _activeControl.Feedback, force)) _midiOutput.Send(message); }
        catch { _midiOutput.Dispose(); _midiOutput = null; throw; }
    }
    private async Task ExecuteAsync(string? id, float? midi = null, bool save = true)
    {
        if (Interlocked.Increment(ref _pendingExecutions) > 32) { Interlocked.Decrement(ref _pendingExecutions); Status("宏执行队列已满，此次触发已丢弃。", true); return; }
        await _executionGate.WaitAsync();
        try
        {
            if (_disposed) return;
            if (id is null) throw new InvalidOperationException("请先新建或选择一个宏。");
            if (save) Save();
            var macro = _get().Control.Macros.FirstOrDefault(x => x.Id == id) ?? throw new InvalidDataException("映射中的宏已不存在。");
            if (!macro.Enabled) { Status($"宏已禁用：{macro.Name}"); return; }
            await MacroExecutor.RunAsync(_get, _set, macro, async request =>
            {
                if (_external is not null) await _external(request);
                else if (request.Kind == ControlActionKind.EngineStart) await _engine.StartAsync(_get());
                else if (request.Kind == ControlActionKind.EngineStop) await _engine.StopAsync();
                else throw new InvalidOperationException("宿主尚未连接此录放音或场景操作。");
            }, midi);
            Status($"已执行：{macro.Name}");
        }
        catch (Exception error) { Status(error.Message, true); }
        finally { _executionGate.Release(); Interlocked.Decrement(ref _pendingExecutions); }
    }
    private void AddMacro()
    {
        if (_control.Macros.Count >= 128) throw new InvalidOperationException("宏数量已达到 128 项上限。");
        var input = _get().Inputs[0]; var macro = new MacroDefinition { Name = $"{input.Name} 静音", Actions = [new() { Kind = ControlActionKind.InputMute, TargetId = input.Id, Mode = ControlValueMode.Toggle }] };
        _control.Macros.Add(macro); RefreshMacros(macro.Id);
    }
    private void DeleteMacro()
    {
        if (Selected is not { } macro) return; _control.Macros.Remove(macro); _control.MidiBindings.RemoveAll(x => x.MacroId == macro.Id); _control.Hotkeys.RemoveAll(x => x.MacroId == macro.Id); RefreshMacros();
    }
    private void AddAction() { if (Selected is not { } macro) throw new InvalidOperationException("请先选择一个宏。"); if (macro.Actions.Count >= 64) throw new InvalidOperationException("每个宏最多 64 项操作。"); macro.Actions.Add(new() { Kind = ControlActionKind.InputMute, TargetId = _get().Inputs[0].Id, Mode = ControlValueMode.Toggle }); RenderSelected(); }
    private void AddMapping() { if (Selected is not { } macro) throw new InvalidOperationException("请先选择一个宏。"); if (_control.MidiBindings.Count >= 256) throw new InvalidOperationException("MIDI 映射已达上限。"); _control.MidiBindings.Add(new() { MacroId = macro.Id }); RenderMappings(); }
    private void AddHotkey()
    {
        if (Selected is not { } macro) throw new InvalidOperationException("请先选择一个宏。");
        if (_control.Hotkeys.Count >= 128) throw new InvalidOperationException("快捷键已达上限。");
        int id = Enumerable.Range(1, 0xBFFF).First(x => _control.Hotkeys.All(h => h.Id != x));
        _control.Hotkeys.Add(new() { Id = id, MacroId = macro.Id, VirtualKey = (uint)(0x70 + _control.Hotkeys.Count % 11) }); RenderHotkeys();
    }
    private void AddTalk()
    {
        if (_control.PushToTalkBindings.Count >= 64) throw new InvalidOperationException("按住说话最多 64 项绑定。");
        _control.PushToTalkBindings.Add(new() { InputId = _get().Inputs[0].Id }); RenderTalk();
    }
    private void AddFeedback()
    {
        if (_control.Feedback.Bindings.Count >= 128) throw new InvalidOperationException("MIDI 反馈最多 128 项。");
        _control.Feedback.Bindings.Add(new() { TargetId = _get().Inputs[0].Id, Number = _control.Feedback.Bindings.Count % 128 }); RenderFeedback();
    }
    private void RefreshMacros(string? selectedId = null)
    {
        selectedId ??= Selected?.Id; _macroList.ItemsSource = null; _macroList.ItemsSource = _control.Macros;
        _macroList.SelectedItem = _control.Macros.FirstOrDefault(x => x.Id == selectedId) ?? _control.Macros.FirstOrDefault(); RenderSelected();
    }
    private void RefreshMacroNames() { _macroList.Items.Refresh(); RenderMappings(); RenderHotkeys(); }
    private void RenderSelected()
    {
        _rebuilding = true; _editors.Clear(); _actions.Children.Clear(); var macro = Selected; _name.Text = macro?.Name ?? ""; _name.IsEnabled = _macroEnabled.IsEnabled = macro is not null; _macroEnabled.IsChecked = macro?.Enabled ?? false;
        if (macro is null) _actions.Children.Add(Text("新建一个宏，组合需要执行的操作。", 13, null, Quiet));
        else foreach (var action in macro.Actions) _actions.Children.Add(ActionRow(macro, action));
        RenderMappings(); RenderHotkeys(); RenderTalk(); RenderFeedback(); _rebuilding = false;
    }
    private UIElement ActionRow(MacroDefinition macro, MacroAction action)
    {
        var box = new StackPanel { Margin = new Thickness(0, 4, 0, 4) }; var first = new WrapPanel(); box.Children.Add(first);
        var kind = EnumCombo(action.Kind, Enum.GetValues<ControlActionKind>(), ActionName, value => { action.Kind = value; action.Mode = ControlValueMode.Set; action.Value = 0; action.UseMidiValue = false; action.TargetId = value is ControlActionKind.OutputGain or ControlActionKind.OutputMute ? _get().Outputs[0].Id : value is ControlActionKind.RecallSnapshot ? "" : _get().Inputs[0].Id; action.OutputId = _get().Outputs[0].Id; RenderSelected(); }); kind.Width = 168; first.Children.Add(kind);
        bool output = action.Kind is ControlActionKind.OutputGain or ControlActionKind.OutputMute;
        bool input = action.Kind is ControlActionKind.InputGain or ControlActionKind.InputMute or ControlActionKind.InputSolo or ControlActionKind.RouteEnabled or ControlActionKind.RouteGain;
        if (input || output)
        {
            var config = _get(); IEnumerable<Choice<string>> choices = output ? config.Outputs.Select(x => new Choice<string>(x.Id, $"{OutputBusAddressing.GetAddress(config, x)} · {x.Name}")) : config.Inputs.Select(x => new Choice<string>(x.Id, x.Name)); var target = Choices(choices, action.TargetId, x => action.TargetId = x); target.Width = 155; first.Children.Add(target);
            if (action.Kind is ControlActionKind.RouteEnabled or ControlActionKind.RouteGain) { var bus = Choices(config.Outputs.Select(x => new Choice<string>(x.Id, $"{OutputBusAddressing.GetAddress(config, x)} · {x.Name}")), action.OutputId, x => action.OutputId = x); bus.Width = 155; first.Children.Add(bus); }
        }
        else if (action.Kind == ControlActionKind.RecallSnapshot) { var scene = new TextBox { Width = 180, Text = action.TargetId, ToolTip = "场景 ID", Margin = new Thickness(3, 0, 3, 0) }; scene.TextChanged += (_, _) => action.TargetId = scene.Text; first.Children.Add(scene); }
        first.Children.Add(Button("移除", () => { macro.Actions.Remove(action); RenderSelected(); }));
        if (input || output)
        {
            var second = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) }; box.Children.Add(second);
            bool gain = action.Kind is ControlActionKind.InputGain or ControlActionKind.OutputGain or ControlActionKind.RouteGain;
            second.Children.Add(EnumCombo(action.Mode, gain ? new[] { ControlValueMode.Set, ControlValueMode.Relative } : new[] { ControlValueMode.Set, ControlValueMode.Toggle }, x => x switch { ControlValueMode.Set => "设定", ControlValueMode.Toggle => "切换开关", _ => "增减 dB" }, x => { action.Mode = x; if (x != ControlValueMode.Set) action.UseMidiValue = false; RenderSelected(); }));
            if (action.Mode == ControlValueMode.Set)
            {
                var midi = new CheckBox { Content = gain ? "用 MIDI 连续值" : "用 MIDI 开关值（≥ 64）", IsChecked = action.UseMidiValue, Margin = new Thickness(8, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center }; midi.Click += (_, _) => { action.UseMidiValue = midi.IsChecked == true; RenderSelected(); }; second.Children.Add(midi);
            }
            if (gain && action.UseMidiValue) { second.Children.Add(Labelled("最小 dB", Number(action.Minimum, x => action.Minimum = x, 62))); second.Children.Add(Labelled("最大 dB", Number(action.Maximum, x => action.Maximum = x, 62))); }
            else if (gain) second.Children.Add(Labelled("dB", Number(action.Value, x => action.Value = x, 68)));
            else if (action.Mode == ControlValueMode.Set && !action.UseMidiValue) second.Children.Add(Choices(new[] { new Choice<float>(0, "关闭"), new(1, "打开") }, action.Value, x => action.Value = x));
        }
        return new Border { BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 4, 0, 8), Child = box };
    }
    private void RenderMappings()
    {
        RemoveEditors(_mappings); _mappings.Children.Clear();
        foreach (var binding in _control.MidiBindings)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            row.Children.Add(EnumCombo(binding.Kind, Enum.GetValues<MidiMessageKind>(), x => x switch { MidiMessageKind.ControlChange => "CC", MidiMessageKind.NoteOn => "音符", _ => "音符释放" }, x => binding.Kind = x));
            row.Children.Add(Labelled("通道 0–16", Integer(binding.Channel, x => binding.Channel = x, 44))); row.Children.Add(Labelled("编号", Integer(binding.Number, x => binding.Number = x, 44)));
            row.Children.Add(EnumCombo(binding.Trigger, Enum.GetValues<MidiTriggerMode>(), x => x switch { MidiTriggerMode.Press => "按下", MidiTriggerMode.Release => "释放", _ => "每条消息" }, x => binding.Trigger = x));
            var macros = Choices(_control.Macros.Select(x => new Choice<string>(x.Id, x.Name)), binding.MacroId, x => binding.MacroId = x); macros.Width = 170; row.Children.Add(macros); row.Children.Add(Button("移除", () => { _control.MidiBindings.Remove(binding); RenderMappings(); })); _mappings.Children.Add(row);
        }
        if (_control.MidiBindings.Count == 0) _mappings.Children.Add(Text("尚无 MIDI 映射。添加映射，或连接控制器后使用学习。", 12, null, Quiet));
    }
    private void RenderHotkeys()
    {
        RemoveEditors(_hotkeys); _hotkeys.Children.Clear();
        foreach (var binding in _control.Hotkeys)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            row.Children.Add(Choices(new[] { new Choice<HotkeyModifiers>(0, "无修饰键"), new(HotkeyModifiers.Control, "Ctrl"), new(HotkeyModifiers.Alt, "Alt"), new(HotkeyModifiers.Shift, "Shift"), new(HotkeyModifiers.Control | HotkeyModifiers.Shift, "Ctrl + Shift"), new(HotkeyModifiers.Control | HotkeyModifiers.Alt, "Ctrl + Alt"), new(HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Alt + Shift"), new(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Ctrl + Alt + Shift") }, binding.Modifiers, x => binding.Modifiers = x));
            var key = new TextBox { Text = KeyInterop.KeyFromVirtualKey((int)binding.VirtualKey).ToString(), Width = 76, Margin = new Thickness(4, 0, 4, 0), ToolTip = "例如 M、Space、F1" };
            Func<bool> validate = () => { try { var value = (Key)new KeyConverter().ConvertFromInvariantString(key.Text)!; binding.VirtualKey = (uint)KeyInterop.VirtualKeyFromKey(value); bool valid = binding.VirtualKey != 0; key.BorderBrush = valid ? Edge : Brushes.IndianRed; return valid; } catch { key.BorderBrush = Brushes.IndianRed; return false; } };
            _editors[key] = validate; key.TextChanged += (_, _) => validate(); row.Children.Add(key);
            var macros = Choices(_control.Macros.Select(x => new Choice<string>(x.Id, x.Name)), binding.MacroId, x => binding.MacroId = x); macros.Width = 200; row.Children.Add(macros); row.Children.Add(Button("移除", () => { _control.Hotkeys.Remove(binding); RenderHotkeys(); })); _hotkeys.Children.Add(row);
        }
        if (_control.Hotkeys.Count == 0) _hotkeys.Children.Add(Text("尚无全局快捷键。快捷键仅在启用并应用配置后注册。", 12, null, Quiet));
    }
    private void RefreshDevices()
    {
        var devices = MidiInputDevice.Enumerate(); _devices.ItemsSource = devices; _devices.DisplayMemberPath = "Name"; _devices.SelectedItem = devices.FirstOrDefault(x => x.Id == _control.MidiDeviceId) ?? devices.FirstOrDefault();
        var outputs = MidiOutputDevice.Enumerate(); _feedbackDevices.ItemsSource = outputs; _feedbackDevices.DisplayMemberPath = "Name"; _feedbackDevices.SelectedItem = outputs.FirstOrDefault(x => x.Id == _control.Feedback.DeviceId) ?? outputs.FirstOrDefault();
        if (devices.Count == 0) _live.Text = "未检测到 MIDI 输入设备。连接设备后刷新。";
    }
    private void RenderTalk()
    {
        RemoveEditors(_talkRows); _talkRows.Children.Clear();
        var safety = new WrapPanel { Margin = new Thickness(0, 3, 0, 6) }; safety.Children.Add(Labelled("网络按住安全时限（1–300 秒）", Integer(_control.RemotePushToTalkTimeoutSeconds, x => _control.RemotePushToTalkTimeoutSeconds = x, 55))); safety.Children.Add(Text("超时自动恢复；继续说话需要再次按下。", 11, null, Quiet)); _talkRows.Children.Add(safety);
        foreach (var binding in _control.PushToTalkBindings)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var enable = new CheckBox { IsChecked = binding.Enabled, ToolTip = "启用此绑定", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) }; enable.Click += (_, _) => binding.Enabled = enable.IsChecked == true; row.Children.Add(enable);
            row.Children.Add(EnumCombo(binding.Trigger, Enum.GetValues<PushToTalkTrigger>(), x => x == PushToTalkTrigger.Midi ? "MIDI 按住" : "键盘按住", x => { binding.Trigger = x; RenderTalk(); }));
            var input = Choices(_get().Inputs.Select(x => new Choice<string>(x.Id, x.Name)), binding.InputId, x => binding.InputId = x); input.Width = 140; row.Children.Add(input);
            if (binding.Trigger == PushToTalkTrigger.Midi)
            {
                row.Children.Add(EnumCombo(binding.MidiKind, new[] { MidiMessageKind.NoteOn, MidiMessageKind.ControlChange }, x => x == MidiMessageKind.NoteOn ? "音符" : "CC ≥ 64", x => binding.MidiKind = x));
                row.Children.Add(Labelled("通道 0–16", Integer(binding.Channel, x => binding.Channel = x, 42))); row.Children.Add(Labelled("编号", Integer(binding.Number, x => binding.Number = x, 42)));
            }
            else
            {
                row.Children.Add(ModifierCombo(binding.Modifiers, x => binding.Modifiers = x)); row.Children.Add(KeyBox(binding.VirtualKey, x => binding.VirtualKey = x));
            }
            row.Children.Add(Button("移除", () => { _control.PushToTalkBindings.Remove(binding); RenderTalk(); })); _talkRows.Children.Add(row);
        }
        if (_control.PushToTalkBindings.Count == 0) _talkRows.Children.Add(Text("尚无按住说话绑定。MIDI 和键盘分别使用左侧对应的启用开关。", 12, null, Quiet));
    }
    private void RenderFeedback()
    {
        RemoveEditors(_feedbackRows); _feedbackRows.Children.Clear();
        foreach (var binding in _control.Feedback.Bindings)
        {
            var section = new StackPanel { Margin = new Thickness(0, 8, 0, 8) }; var row = new WrapPanel(); section.Children.Add(row);
            var enable = new CheckBox { IsChecked = binding.Enabled, ToolTip = "启用此反馈", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) }; enable.Click += (_, _) => binding.Enabled = enable.IsChecked == true; row.Children.Add(enable);
            row.Children.Add(EnumCombo(binding.Source, Enum.GetValues<ControlActionKind>().Where(x => x <= ControlActionKind.RouteGain), ActionName, x => { binding.Source = x; binding.TargetId = x is ControlActionKind.OutputGain or ControlActionKind.OutputMute ? _get().Outputs[0].Id : _get().Inputs[0].Id; binding.OutputId = _get().Outputs[0].Id; RenderFeedback(); }));
            bool output = binding.Source is ControlActionKind.OutputGain or ControlActionKind.OutputMute; var configuration = _get();
            IEnumerable<Choice<string>> choices = output ? configuration.Outputs.Select(x => new Choice<string>(x.Id, $"{OutputBusAddressing.GetAddress(configuration, x)} · {x.Name}")) : configuration.Inputs.Select(x => new Choice<string>(x.Id, x.Name)); var target = Choices(choices, binding.TargetId, x => binding.TargetId = x); target.Width = 135; row.Children.Add(target);
            if (binding.Source is ControlActionKind.RouteEnabled or ControlActionKind.RouteGain) { var bus = Choices(configuration.Outputs.Select(x => new Choice<string>(x.Id, $"{OutputBusAddressing.GetAddress(configuration, x)} · {x.Name}")), binding.OutputId, x => binding.OutputId = x); bus.Width = 135; row.Children.Add(bus); }
            row.Children.Add(EnumCombo(binding.Kind, new[] { MidiMessageKind.ControlChange, MidiMessageKind.NoteOn }, x => x == MidiMessageKind.ControlChange ? "CC" : "音符 / LED", x => binding.Kind = x));
            row.Children.Add(Labelled("通道", Integer(binding.Channel, x => binding.Channel = x, 40))); row.Children.Add(Labelled("编号", Integer(binding.Number, x => binding.Number = x, 40))); row.Children.Add(Button("移除", () => { _control.Feedback.Bindings.Remove(binding); RenderFeedback(); }));
            var scale = new WrapPanel { Margin = new Thickness(20, 7, 0, 0) }; section.Children.Add(scale);
            if (binding.Source is ControlActionKind.InputGain or ControlActionKind.OutputGain or ControlActionKind.RouteGain) { scale.Children.Add(Labelled("最小 dB", Number(binding.Minimum, x => binding.Minimum = x, 60))); scale.Children.Add(Labelled("最大 dB", Number(binding.Maximum, x => binding.Maximum = x, 60))); }
            var invert = new CheckBox { Content = "反向反馈", IsChecked = binding.Invert, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }; invert.Click += (_, _) => binding.Invert = invert.IsChecked == true; scale.Children.Add(invert); _feedbackRows.Children.Add(section);
        }
        if (_control.Feedback.Bindings.Count == 0) _feedbackRows.Children.Add(Text("尚无状态反馈映射。选择硬件控制器输出端后再启用反馈。", 12, null, Quiet));
    }
    private ComboBox ModifierCombo(HotkeyModifiers modifiers, Action<HotkeyModifiers> set) => Choices(new[] { new Choice<HotkeyModifiers>(0, "无修饰键"), new(HotkeyModifiers.Control, "Ctrl"), new(HotkeyModifiers.Alt, "Alt"), new(HotkeyModifiers.Shift, "Shift"), new(HotkeyModifiers.Control | HotkeyModifiers.Shift, "Ctrl + Shift"), new(HotkeyModifiers.Control | HotkeyModifiers.Alt, "Ctrl + Alt"), new(HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Alt + Shift"), new(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Ctrl + Alt + Shift") }, modifiers, set);
    private TextBox KeyBox(uint virtualKey, Action<uint> set)
    {
        var key = new TextBox { Text = KeyInterop.KeyFromVirtualKey((int)virtualKey).ToString(), Width = 76, Margin = new Thickness(4, 0, 4, 0), ToolTip = "例如 T、Space、F1" };
        Func<bool> validate = () => { try { uint value = (uint)KeyInterop.VirtualKeyFromKey((Key)new KeyConverter().ConvertFromInvariantString(key.Text)!); bool valid = value != 0; key.BorderBrush = valid ? Edge : Brushes.IndianRed; if (valid) set(value); return valid; } catch { key.BorderBrush = Brushes.IndianRed; return false; } };
        _editors[key] = validate; key.TextChanged += (_, _) => validate(); return key;
    }
    private static ControlConfiguration Clone(ControlConfiguration configuration) => JsonSerializer.Deserialize<ControlConfiguration>(JsonSerializer.Serialize(configuration))!;
    private void Safe(Action action) { try { action(); } catch (Exception error) { Status(error.Message, true); } }
    private void Status(string text, bool error = false) { _status.Text = text; _status.Foreground = error ? Alert : Quiet; }
    private Button Button(string text, Action action) { var button = new Button { Content = text, Padding = new Thickness(11, 7, 11, 7), Margin = new Thickness(0, 0, 6, 0), FontSize = 12 }; button.Click += (_, _) => Safe(action); return button; }
    private static TextBlock Text(string text, double size, FontWeight? weight = null, Brush? color = null) => new() { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = color ?? Brushes.WhiteSmoke, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
    private UIElement Section(string title, string description, string button, Action action) { var panel = new DockPanel { Margin = new Thickness(0, 16, 0, 8) }; var add = Button(button, action); add.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(add, Dock.Right); panel.Children.Add(add); var copy = new StackPanel(); copy.Children.Add(Text(title, 14, FontWeights.SemiBold)); copy.ToolTip = description; add.ToolTip = description; panel.Children.Add(copy); return panel; }
    private static UIElement Labelled(string text, UIElement control) { var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 5, 0) }; row.Children.Add(new TextBlock { Text = text, Foreground = Quiet, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) }); row.Children.Add(control); return row; }
    private ComboBox EnumCombo<T>(T selected, IEnumerable<T> values, Func<T, string> label, Action<T> changed) where T : struct, Enum => Choices(values.Select(x => new Choice<T>(x, label(x))), selected, changed);
    private static ComboBox Choices<T>(IEnumerable<Choice<T>> choices, T selected, Action<T> changed) { var items = choices.ToArray(); var box = new ComboBox { ItemsSource = items, DisplayMemberPath = "Label", MinWidth = 85, MaxWidth = 218, Margin = new Thickness(0, 0, 6, 0) }; box.SelectedItem = items.FirstOrDefault(x => EqualityComparer<T>.Default.Equals(x.Value, selected)); box.SelectionChanged += (_, _) => { if (box.SelectedItem is Choice<T> item) changed(item.Value); }; return box; }
    private TextBox Number(float value, Action<float> changed, double width)
    {
        var box = new TextBox { Width = width, Text = value.ToString("0.###", CultureInfo.InvariantCulture), Margin = new Thickness(0, 0, 4, 0) };
        Func<bool> validate = () => { bool valid = float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) && float.IsFinite(number); box.BorderBrush = valid ? Edge : Brushes.IndianRed; if (valid) changed(number); return valid; };
        _editors[box] = validate; box.TextChanged += (_, _) => validate(); return box;
    }
    private TextBox Integer(int value, Action<int> changed, double width)
    {
        var box = new TextBox { Width = width, Text = value.ToString(CultureInfo.InvariantCulture), Margin = new Thickness(0, 0, 4, 0) };
        Func<bool> validate = () => { bool valid = int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number); box.BorderBrush = valid ? Edge : Brushes.IndianRed; if (valid) changed(number); return valid; };
        _editors[box] = validate; box.TextChanged += (_, _) => validate(); return box;
    }
    private void RemoveEditors(DependencyObject parent) { foreach (var box in _editors.Keys.Where(x => IsDescendant(x, parent)).ToArray()) _editors.Remove(box); }
    private static bool IsDescendant(DependencyObject item, DependencyObject parent) { for (DependencyObject? current = item; current is not null; current = VisualTreeHelper.GetParent(current)) if (current == parent) return true; return false; }
    private static string ActionName(ControlActionKind kind) => kind switch { ControlActionKind.InputGain => "输入增益 dB", ControlActionKind.OutputGain => "总线增益 dB", ControlActionKind.InputMute => "输入静音", ControlActionKind.OutputMute => "总线静音", ControlActionKind.InputSolo => "输入独听", ControlActionKind.RouteEnabled => "路由开关", ControlActionKind.RouteGain => "路由增益 dB", ControlActionKind.RecallSnapshot => "调用场景", ControlActionKind.EngineStart => "启动引擎", ControlActionKind.EngineStop => "停止引擎", ControlActionKind.RecorderStart => "开始录音", ControlActionKind.RecorderStop => "停止录音", ControlActionKind.PlayerPlay => "播放", ControlActionKind.PlayerPause => "暂停播放", _ => "停止播放" };
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _timer.Stop(); _talk.Clear(); _midiOutput?.Dispose(); _midiOutput = null; _midi?.Dispose(); _midi = null; _registry?.Dispose(); _registry = null; _source?.RemoveHook(WindowMessage); _source = null;
        while (_inbox.TryDequeue(out _)) { }
    }
}
