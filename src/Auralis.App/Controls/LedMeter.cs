using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace Auralis.App.Controls;

/// <summary>Stereo sample-peak meter. Unlit segments represent silence; no generated levels are used.</summary>
public sealed class LedMeter : FrameworkElement
{
    private double _leftDb = -60, _rightDb = -60, _rmsDb = -60, _leftHold = -60, _rightHold = -60;
    private long _leftHoldAt, _rightHoldAt;
    private static readonly Brush Well = ConsoleDrawing.ColorBrush("#0A0D11");
    private static readonly Brush Off = ConsoleDrawing.ColorBrush("#263846");
    private static readonly Brush WarmOff = ConsoleDrawing.ColorBrush("#413A31");
    private static readonly Brush ClipOff = ConsoleDrawing.ColorBrush("#492F3B");
    private static readonly Brush Hold = ConsoleDrawing.ColorBrush("#E0E5E9");

    public LedMeter() { SnapsToDevicePixels = true; IsHitTestVisible = false; AutomationProperties.SetName(this, "立体声电平表"); }
    protected override Size MeasureOverride(Size availableSize) => ConsoleDrawing.MeasureWithin(availableSize, 44, 160);
    protected override AutomationPeer OnCreateAutomationPeer() => new MeterAutomationPeer(this);

    public void Update(float peakLeft, float peakRight, float rms = 0)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => Update(peakLeft, peakRight, rms))); return; }
        _leftDb = Decibels(peakLeft); _rightDb = Decibels(peakRight); _rmsDb = Decibels(rms);
        var now = Environment.TickCount64; UpdateHold(_leftDb, ref _leftHold, ref _leftHoldAt, now); UpdateHold(_rightDb, ref _rightHold, ref _rightHoldAt, now);
        InvalidateVisual();
    }

    public void Clear()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(Clear); return; }
        _leftDb = _rightDb = _rmsDb = _leftHold = _rightHold = -60; _leftHoldAt = _rightHoldAt = 0; InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing); var width = ActualWidth; var height = ActualHeight; if (width < 20 || height < 36) return;
        var top = 10.0; var bottom = height - 31; var scaleHeight = Math.Max(1, bottom - top); var barWidth = Math.Max(4, Math.Min(8, (width - 20) / 2)); var leftX = 2.0; var rightX = leftX + barWidth + 4;
        drawing.DrawRoundedRectangle(Well, null, new Rect(0, top - 3, rightX + barWidth + 2, scaleHeight + 6), 2, 2);
        int segments = Math.Clamp((int)(scaleHeight / 4), 24, 80); var segmentHeight = scaleHeight / segments;
        for (int segment = 0; segment < segments; segment++)
        {
            var threshold = -60 + (segment + 1) * 60.0 / segments; var y = bottom - (segment + 1) * segmentHeight;
            var activeBrush = threshold >= -3 ? ConsoleDrawing.Red : threshold >= -9 ? ConsoleDrawing.Amber : ConsoleDrawing.Teal;
            var inactiveBrush = threshold >= -3 ? ClipOff : threshold >= -9 ? WarmOff : Off;
            var segmentSize = Math.Max(1, segmentHeight - 1.2);
            drawing.DrawRectangle(_leftDb >= threshold ? activeBrush : inactiveBrush, null, new Rect(leftX, y, barWidth, segmentSize));
            drawing.DrawRectangle(_rightDb >= threshold ? activeBrush : inactiveBrush, null, new Rect(rightX, y, barWidth, segmentSize));
        }
        DrawHold(drawing, _leftHold, leftX, barWidth, top, bottom); DrawHold(drawing, _rightHold, rightX, barWidth, top, bottom);
        foreach (var tick in new[] { 0, -6, -12, -24, -48, -60 })
        {
            var text = ConsoleDrawing.Text(this, tick.ToString(CultureInfo.InvariantCulture), 10, ConsoleDrawing.Muted, true);
            drawing.DrawText(text, new Point(Math.Min(rightX + barWidth + 4, width - text.Width), top + -tick / 60.0 * scaleHeight - text.Height / 2));
        }
        ConsoleDrawing.CenterText(drawing, this, "L", 9, ConsoleDrawing.Muted, leftX + barWidth / 2, height - 25, true);
        ConsoleDrawing.CenterText(drawing, this, "R", 9, ConsoleDrawing.Muted, rightX + barWidth / 2, height - 23, true);
        var peak = Math.Max(_leftDb, _rightDb); var value = peak <= -60 ? "−∞" : peak.ToString("0.0", CultureInfo.InvariantCulture);
        ConsoleDrawing.CenterText(drawing, this, value, 10, peak >= -.1 ? ConsoleDrawing.Red : ConsoleDrawing.Muted, width / 2, height - 14, true);
    }

    private static void DrawHold(DrawingContext drawing, double value, double x, double width, double top, double bottom)
    {
        if (value <= -60) return; var y = top + -value / 60 * (bottom - top); drawing.DrawRectangle(Hold, null, new Rect(x, y, width, 1));
    }
    private static void UpdateHold(double value, ref double held, ref long at, long now)
    {
        if (value >= held) { held = value; at = now; }
        else if (now - at > 1200) { held = value; at = now; }
    }
    private static double Decibels(float value) => !float.IsFinite(value) || value <= .001f ? -60 : Math.Clamp(20 * Math.Log10(value), -60, 0);

    private sealed class MeterAutomationPeer(LedMeter owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(LedMeter); protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;
        protected override string GetHelpTextCore() => $"左声道 {owner._leftDb:0.0} dBFS，右声道 {owner._rightDb:0.0} dBFS，RMS {owner._rmsDb:0.0} dBFS";
    }
}
