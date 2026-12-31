using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App.Controls;

/// <summary>All available channel peaks and actual processor gain reduction for one selected strip.</summary>
public sealed class ChannelActivityMeter : FrameworkElement
{
    private const double MinimumDb = -60;
    private const double ReductionScaleDb = 24;
    private readonly double[] _channelDb = new double[8];
    private readonly float[] _reductionDb = new float[4];
    private int _channelCount = 2;
    private static readonly Brush Well = ConsoleDrawing.ColorBrush("#0B0E12");
    private static readonly Brush Inactive = ConsoleDrawing.ColorBrush("#29312F");
    private static readonly Brush InactiveWarm = ConsoleDrawing.ColorBrush("#38342B");
    private static readonly Brush InactiveClip = ConsoleDrawing.ColorBrush("#3C2C30");
    private static readonly Brush ReductionWell = ConsoleDrawing.ColorBrush("#2B3039");
    private static readonly Pen Divider = new(ConsoleDrawing.ColorBrush("#313640"), 1);
    private static readonly string[] ReductionLabels = ["压缩", "噪声门", "去齿", "限幅"];

    public ChannelActivityMeter()
    {
        Array.Fill(_channelDb, MinimumDb);
        SnapsToDevicePixels = true;
        AutomationProperties.SetName(this, "选中通道的多声道峰值和增益衰减");
        ToolTip = "左侧分别显示每个声道的峰值（dBFS）。右侧显示处理器实际增益衰减；图条范围为 0–24 dB，数值显示完整衰减。";
    }

    /// <summary>Number of independent peaks supplied by the last update; legacy readings contain two.</summary>
    public int ChannelCount => _channelCount;

    protected override Size MeasureOverride(Size availableSize) => ConsoleDrawing.MeasureWithin(availableSize, 240, 140);
    protected override AutomationPeer OnCreateAutomationPeer() => new ActivityAutomationPeer(this);

    /// <summary>Copies only supplied measurements. No smoothing, generated activity, or estimated reduction is applied.</summary>
    public void Update(MeterReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (!Dispatcher.CheckAccess())
        {
            // A producer may reuse its peak array immediately after publishing the snapshot.
            var stable = reading with { ChannelPeaks = reading.ChannelPeaks?.Take(8).ToArray() };
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => Update(stable)));
            return;
        }
        if (reading.ChannelPeaks is { Count: > 0 } peaks)
        {
            _channelCount = Math.Min(8, peaks.Count);
            for (var channel = 0; channel < _channelCount; channel++) _channelDb[channel] = Decibels(peaks[channel]);
        }
        else
        {
            _channelCount = 2;
            _channelDb[0] = Decibels(reading.PeakLeft);
            _channelDb[1] = Decibels(reading.PeakRight);
        }
        for (var channel = _channelCount; channel < _channelDb.Length; channel++) _channelDb[channel] = MinimumDb;
        _reductionDb[0] = Reduction(reading.CompressorReductionDb);
        _reductionDb[1] = Reduction(reading.GateReductionDb);
        _reductionDb[2] = Reduction(reading.DeEsserReductionDb);
        _reductionDb[3] = Reduction(reading.LimiterReductionDb);
        InvalidateVisual();
    }

    public void Clear()
    {
        if (!Dispatcher.CheckAccess()) { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Clear); return; }
        Array.Fill(_channelDb, MinimumDb); Array.Clear(_reductionDb); InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing); var width = ActualWidth; var height = ActualHeight;
        if (width < 150 || height < 80) return;
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        var split = Math.Floor(width * .56);
        DrawPeaks(drawing, split - 10, height);
        drawing.DrawLine(Divider, new Point(split, 2), new Point(split, height - 3));
        DrawReductions(drawing, split + 12, width - split - 12, height);
    }

    private void DrawPeaks(DrawingContext drawing, double width, double height)
    {
        DrawText(drawing, $"{_channelCount} 声道峰值", 10, ConsoleDrawing.Foreground, 0, 0);
        var unit = ConsoleDrawing.Text(this, "dBFS", 8, ConsoleDrawing.Muted); drawing.DrawText(unit, new Point(width - unit.Width, 2));
        const double top = 25; var bottom = height - 29; var barAreaWidth = width - 17; var channelWidth = barAreaWidth / _channelCount;
        var barWidth = Math.Min(12, Math.Max(4, channelWidth - 5)); var barHeight = Math.Max(1, bottom - top);
        const int segments = 20; var step = barHeight / segments;
        for (var channel = 0; channel < _channelCount; channel++)
        {
            var center = (channel + .5) * channelWidth; var x = center - barWidth / 2;
            drawing.DrawRectangle(Well, null, new Rect(x - 1, top - 2, barWidth + 2, barHeight + 4));
            for (var segment = 0; segment < segments; segment++)
            {
                var threshold = MinimumDb + (segment + 1) * -MinimumDb / segments;
                var active = threshold >= -3 ? ConsoleDrawing.Red : threshold >= -9 ? ConsoleDrawing.Amber : ConsoleDrawing.Teal;
                var inactive = threshold >= -3 ? InactiveClip : threshold >= -9 ? InactiveWarm : Inactive;
                drawing.DrawRectangle(_channelDb[channel] >= threshold ? active : inactive, null, new Rect(x, bottom - (segment + 1) * step, barWidth, Math.Max(.7, step - 1)));
            }
            ConsoleDrawing.CenterText(drawing, this, (channel + 1).ToString(CultureInfo.InvariantCulture), 8, ConsoleDrawing.Muted, center, bottom + 6, true);
        }
        foreach (var tick in new[] { 0, -24, -60 })
        {
            var text = ConsoleDrawing.Text(this, tick.ToString(CultureInfo.InvariantCulture), 7, ConsoleDrawing.Muted, true);
            drawing.DrawText(text, new Point(width - text.Width, top + -tick / 60.0 * barHeight - text.Height / 2));
        }
        var highest = _channelDb.Take(_channelCount).Max();
        DrawText(drawing, highest <= MinimumDb ? "峰值 −∞" : $"峰值 {highest:0.0}", 9, highest >= -.1 ? ConsoleDrawing.Red : ConsoleDrawing.Muted, 0, height - 12, true);
    }

    private void DrawReductions(DrawingContext drawing, double left, double width, double height)
    {
        DrawText(drawing, "GR / dB", 10, ConsoleDrawing.Foreground, left, 0);
        var rowHeight = (height - 23) / 4;
        for (var processor = 0; processor < 4; processor++)
        {
            var y = 23 + processor * rowHeight; var reduction = _reductionDb[processor];
            var color = reduction > 0 ? processor == 3 ? ConsoleDrawing.Red : ConsoleDrawing.Amber : ConsoleDrawing.Muted;
            DrawText(drawing, ReductionLabels[processor], 9, ConsoleDrawing.Muted, left, y);
            var value = ConsoleDrawing.Text(this, reduction.ToString("0.0", CultureInfo.InvariantCulture), 10, color, true);
            drawing.DrawText(value, new Point(left + width - value.Width, y - .5));
            drawing.DrawRectangle(ReductionWell, null, new Rect(left, y + 14, width, 3));
            var fraction = Math.Clamp(reduction / ReductionScaleDb, 0, 1);
            if (fraction > 0) drawing.DrawRectangle(color, null, new Rect(left, y + 14, width * fraction, 3));
        }
    }

    private void DrawText(DrawingContext drawing, string text, double size, Brush brush, double x, double y, bool number = false) => drawing.DrawText(ConsoleDrawing.Text(this, text, size, brush, number), new Point(x, y));
    private static double Decibels(float peak) => !float.IsFinite(peak) || peak <= .001f ? MinimumDb : Math.Clamp(20 * Math.Log10(peak), MinimumDb, 0);
    private static float Reduction(float value) => float.IsFinite(value) && value > 0 ? value : 0;

    private string DescribeMeasurements()
    {
        var text = new StringBuilder();
        for (var channel = 0; channel < _channelCount; channel++) text.Append($"声道{channel + 1} {(_channelDb[channel] <= MinimumDb ? "静音" : _channelDb[channel].ToString("0.0", CultureInfo.CurrentCulture) + " dBFS")}，");
        for (var processor = 0; processor < 4; processor++) text.Append($"{ReductionLabels[processor]}衰减 {_reductionDb[processor]:0.0} dB{(processor == 3 ? "。" : "，")}");
        return text.ToString();
    }

    private sealed class ActivityAutomationPeer(ChannelActivityMeter owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(ChannelActivityMeter);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetHelpTextCore() => owner.DescribeMeasurements();
        protected override string GetItemStatusCore() => owner.DescribeMeasurements();
    }
}
