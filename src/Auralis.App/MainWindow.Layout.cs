using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using Auralis.App.Controls;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private int _sizedVisibleCount = -1;
    private bool? _sizedOutputBank;
    private bool _adaptiveLayoutVerified;
    private int _controlBindingChecks;
    private int VisibleBankCount => _outputBank ? _configuration.Outputs.Count : _configuration.Inputs.Count;
    private const double ConsoleFixedWidth = RailWidth + 20;
    private const double NarrowestStrip = 156;
    private double PreferredBankWidth => Math.Clamp(VisibleBankCount <= 3 ? 700 : ConsoleFixedWidth + VisibleBankCount * 214, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));

    private void FitWindowToChannels()
    {
        if (_sizedVisibleCount == VisibleBankCount && _sizedOutputBank == _outputBank) return;
        bool resize = _sizedVisibleCount != VisibleBankCount;
        _sizedVisibleCount = VisibleBankCount; _sizedOutputBank = _outputBank;
        if (!resize) return; // Keep a user resize when both banks have the same number of strips.
        var work = SystemParameters.WorkArea;
        var width = PreferredBankWidth;
        var needsScroll = VisibleBankCount * NarrowestStrip > width - ConsoleFixedWidth + .1;
        var height = (VisibleBankCount == 1 ? 672 : 804) + (needsScroll ? SystemParameters.HorizontalScrollBarHeight : 0);
        Width = width; Height = Math.Clamp(height, MinHeight, Math.Max(MinHeight, work.Height));
        if (IsLoaded && WindowState == WindowState.Normal)
        {
            Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - Width));
            Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
        }
    }

    private void UpdateStripWidths()
    {
        if (_stripBorders.Count == 0) return;
        double windowWidth = Content is FrameworkElement { ActualWidth: > 0 } content ? content.ActualWidth : Width;
        if (_bufferLabel is not null) _bufferLabel.Visibility = windowWidth >= 870 ? Visibility.Visible : Visibility.Collapsed;
        double available = _stripScroll is { ViewportWidth: > 0 } ? _stripScroll.ViewportWidth : windowWidth - ConsoleFixedWidth;
        double height = _stripScroll is { ViewportHeight: > 0 } ? _stripScroll.ViewportHeight : Height - CaptionHeight - 156;
        // Divide in physical pixels so a rounding remainder never introduces a scrollbar at 125/150% DPI.
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double step = Math.Max(NarrowestStrip, available / _stripBorders.Count) * scale;
        int position = 0;
        foreach (var strip in _stripBorders.Values)
        {
            var width = (Math.Round((position + 1) * step) - Math.Round(position * step)) / scale;
            strip.Width = width - 8;
            strip.MinHeight = Math.Max(0, height - 4);
            position++;
        }
    }

    private void ArrangeSmokeSurface()
    {
        var surface = (FrameworkElement)Content;
        var size = new Size(Math.Max(1, Width), Math.Max(1, Height));
        surface.Measure(size); surface.Arrange(new Rect(new Point(), size)); surface.UpdateLayout();
        UpdateStripWidths(); surface.UpdateLayout();
    }

    internal void VerifyAdaptiveLayout()
    {
        var original = _configuration; var originalBank = _outputBank; var originalSelection = _selectedId; var originalInputSelection = _selectedInputId; var originalOutputSelection = _selectedOutputId; var originalWidth = Width; var originalHeight = Height;
        var work = SystemParameters.WorkArea;
        var resizedWidth = Width + 64 <= work.Width ? Width + 64 : Math.Max(MinWidth, Width - 64);
        var resizedHeight = Height + 24 <= work.Height ? Height + 24 : Math.Max(MinHeight, Height - 24);
        Width = resizedWidth; Height = resizedHeight; RebuildMixer();
        if (Math.Abs(Width - resizedWidth) > .1 || Math.Abs(Height - resizedHeight) > .1)
            throw new InvalidOperationException("刷新设备或重建相同通道数时覆盖了用户窗口大小。");
        var replacement = original.Clone(); replacement.BlockSize = original.BlockSize == 256 ? 512 : 256;
        _configuration = replacement; RebuildMixer();
        if (Math.Abs(Width - resizedWidth) > .1 || Math.Abs(Height - resizedHeight) > .1)
            throw new InvalidOperationException("通道数量未变的场景覆盖了用户窗口大小。");
        _configuration = MixerConfiguration.CreateDefault(_outputBank ? original.Inputs.Count : original.Inputs.Count == 1 ? 2 : 1, _outputBank ? original.Outputs.Count == 1 ? 2 : 1 : original.Outputs.Count);
        RebuildMixer();
        if (Math.Abs(Width - PreferredBankWidth) > .1 || _sizedVisibleCount != VisibleBankCount)
            throw new InvalidOperationException("更改场景通道数量时未重新适配窗口。");
        _configuration = MixerConfiguration.CreateDefault(3, 10); _outputBank = false; RebuildMixer(); VerifyStartup();
        var inputWidth = Width; SelectChannel(_configuration.Inputs[2].Id);
        SwitchConsoleBank(true); VerifyStartup();
        if (Math.Abs(Width - PreferredBankWidth) > .1 || !(_selectedId.StartsWith("out-", StringComparison.Ordinal)) || Width < inputWidth)
            throw new InvalidOperationException("3 路输入 / 10 路输出场景的子选项卡适配失败。");
        SelectChannel(_configuration.Outputs[8].Id); SwitchConsoleBank(false); VerifyStartup();
        if (_selectedId != _configuration.Inputs[2].Id || Math.Abs(Width - inputWidth) > .1)
            throw new InvalidOperationException("切回输入总线未恢复该组选中的通道与自适应窗口。");
        SwitchConsoleBank(true);
        if (_selectedId != _configuration.Outputs[8].Id) throw new InvalidOperationException("输出总线选择未保留。");
        _configuration = original; _outputBank = originalBank; _selectedId = originalSelection; _selectedInputId = originalInputSelection; _selectedOutputId = originalOutputSelection; _sizedVisibleCount = -1; RebuildMixer();
        if (Math.Abs(Width - originalWidth) > .1 || Math.Abs(Height - originalHeight) > .1)
            throw new InvalidOperationException("恢复原通道数量后窗口未恢复自适应尺寸。");
        ArrangeSmokeSurface();
        if (Width > work.Width + .1 || Height > work.Height + .1)
            throw new InvalidOperationException("自适应窗口超出了屏幕工作区。");
        _adaptiveLayoutVerified = true;
        VerifyBusAddressing();
        VerifyControlBindings();
    }

    private void VerifyControlBindings()
    {
        if (!_smokeTesting) throw new InvalidOperationException("控件验证只能在无音频设备烟测中运行。");
        var original = _configuration; var bank = _outputBank; var selected = _selectedId; var inputSelection = _selectedInputId; var outputSelection = _selectedOutputId; var width = Width; var height = Height;
        int checks = 0;
        void Check(bool valid, string detail) { if (!valid) throw new InvalidOperationException("控件绑定验证失败：" + detail); checks++; }
        static IRangeValueProvider Range(FrameworkElement element) => (IRangeValueProvider)(UIElementAutomationPeer.CreatePeerForElement(element)?.GetPattern(PatternInterface.RangeValue) ?? throw new InvalidOperationException("增益控件缺少 RangeValue 自动化接口。"));
        try
        {
            _configuration = original.Clone(); _outputBank = false; RebuildMixer(); ArrangeSmokeSurface();
            string inputId = _configuration.Inputs[0].Id; var inputStrip = _stripBorders[inputId];
            var fader = VisualDescendants<ConsoleFader>(inputStrip).Single(); var inputRange = Range(fader);
            inputRange.SetValue(-12.5); Check(Input(inputId).GainDb == -12.5f && fader.Value == -12.5, "输入推子未写入当前通道的 dB 值");
            var retiredInput = Input(inputId); _configuration = _configuration.Clone();
            inputRange.SetValue(-24.25); Check(Input(inputId).GainDb == -24.25f && retiredInput.GainDb == -12.5f, "场景替换后的输入推子写入了旧对象");
            inputRange.SetValue(-60); Check(Input(inputId).GainDb == -60, "输入推子下限未传递");
            inputRange.SetValue(12); Check(Input(inputId).GainDb == 12, "输入推子上限未传递");
            inputRange.SetValue(0); Check(Input(inputId).GainDb == 0, "输入推子单位增益未传递");
            var pan = VisualDescendants<RotaryKnob>(inputStrip).Single(control => control.Label == "声像");
            double targetPan = Math.Abs(retiredInput.Pan - .37) < .00001 ? -.37 : .37;
            Range(pan).SetValue(targetPan); Check(Math.Abs(Input(inputId).Pan - targetPan) < .00001 && Input(inputId).Pan != retiredInput.Pan, "场景替换后的声像旋钮写入了旧对象");
            var mute = VisualDescendants<ToggleButton>(inputStrip).Single(control => Equals(control.Content, "静音"));
            bool oldMute = retiredInput.Muted; mute.IsChecked = !oldMute; Check(Input(inputId).Muted != oldMute && retiredInput.Muted == oldMute, "静音未修改当前通道");
            var send = _sendToggles.First(item => item.Input == inputId); var retiredRoute = Route(send.Input, send.Output); bool beforeSend = retiredRoute.Enabled;
            _configuration = _configuration.Clone(); send.Button.IsChecked = !beforeSend; Check(Route(send.Input, send.Output).Enabled != beforeSend && retiredRoute.Enabled == beforeSend, "总线发送修改了旧路由");
            _outputBank = true; RebuildMixer(); ArrangeSmokeSurface();
            string outputId = _configuration.Outputs[0].Id; var outputStrip = _stripBorders[outputId];
            var outputRange = Range(VisualDescendants<ConsoleFader>(outputStrip).Single());
            outputRange.SetValue(-6.5); Check(Output(outputId).GainDb == -6.5f, "输出推子未传递 dB 值");
            var retiredOutput = Output(outputId); _configuration = _configuration.Clone();
            outputRange.SetValue(-31.5); Check(Output(outputId).GainDb == -31.5f && retiredOutput.GainDb == -6.5f, "场景替换后的输出推子写入了旧对象");
            var delay = VisualDescendants<RotaryKnob>(outputStrip).Single(control => control.Label == "延时" && control.Maximum == 2000); double previousDelay = retiredOutput.Processing.DelayMs;
            Range(delay).SetValue(previousDelay == 123 ? 124 : 123); Check(Output(outputId).Processing.DelayMs != previousDelay && retiredOutput.Processing.DelayMs == previousDelay, "场景替换后的延时旋钮写入了旧对象");
            _controlBindingChecks = checks;
        }
        finally
        {
            _configuration = original; _outputBank = bank; _selectedId = selected; _selectedInputId = inputSelection; _selectedOutputId = outputSelection;
            RebuildMixer(); Width = width; Height = height; ArrangeSmokeSurface();
        }
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index); if (child is T match) yield return match;
            foreach (var descendant in VisualDescendants<T>(child)) yield return descendant;
        }
    }

    private object GetLayoutDiagnostics()
    {
        var content = (FrameworkElement)Content; var work = SystemParameters.WorkArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var stripBounds = _stripBorders.Select(pair => new { id = pair.Key, width = pair.Value.ActualWidth, height = pair.Value.ActualHeight }).ToArray();
        return new
        {
            units = "WPF device independent pixels",
            dpi = new { scaleX = dpi.DpiScaleX, scaleY = dpi.DpiScaleY, pixelsPerDip = dpi.PixelsPerDip },
            adaptiveLayoutChecksPassed = _adaptiveLayoutVerified,
            controlBindingChecksPassed = _controlBindingChecks,
            busAddressChecksPassed = _busAddressChecksPassed,
            legacyBusMigrationChecksPassed = _legacyBusMigrationChecksPassed,
            networkDraftChecksPassed = _networkDraftChecksPassed,
            outputAddresses = _configuration.Outputs.Select(bus => new { id = bus.Id, address = OutputBusAddressing.GetAddress(_configuration, bus), deviceId = bus.DeviceId, description = BusDescription(bus.Id) }).ToArray(),
            window = new { width = Width, height = Height, minWidth = MinWidth, minHeight = MinHeight },
            workArea = new { left = work.Left, top = work.Top, width = work.Width, height = work.Height },
            content = new { width = content.ActualWidth, height = content.ActualHeight },
            toolbar = new (string name, FrameworkElement control)[] { ("start", _startButton), ("stop", _stopButton), ("engineBuffer", _bufferChoice), ("mixFormat", _formatReadout), ("driverState", _driverState), ("refresh", _refreshButton) }.Select(item => { bool attached = item.control.IsDescendantOf(content); var point = attached ? item.control.TranslatePoint(new Point(), content) : new Point(); return new { name = item.name, left = point.X, right = point.X + item.control.ActualWidth, width = item.control.ActualWidth, visible = attached && item.control.Visibility == Visibility.Visible }; }).ToArray(),
            inspectorWidth = 0,
            channelBank = new { selectedTab = _outputBank ? "outputs" : "inputs", selectedChannelId = _selectedId, actualWidth = _stripHost.ActualWidth, desiredWidth = _stripHost.DesiredSize.Width, count = _stripBorders.Count },
            channelScroll = new { viewportWidth = _stripScroll?.ViewportWidth, extentWidth = _stripScroll?.ExtentWidth, horizontalRange = _stripScroll?.ScrollableWidth, viewportHeight = _stripScroll?.ViewportHeight, extentHeight = _stripScroll?.ExtentHeight, verticalRange = _stripScroll?.ScrollableHeight },
            matrixScroll = new { viewportWidth = _matrixScroll?.ViewportWidth, horizontalRange = _matrixScroll?.ScrollableWidth, viewportHeight = _matrixScroll?.ViewportHeight, verticalRange = _matrixScroll?.ScrollableHeight },
            strips = stripBounds
        };
    }
}
