using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Auralis.App.Controls;

/// <summary>Precision rotary parameter control, with a numeric readout and a fixed 270° scale.</summary>
public sealed class RotaryKnob : FrameworkElement
{
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(RotaryKnob), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender, RangeChanged), IsFinite);
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(RotaryKnob), new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, RangeChanged), IsFinite);
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(RotaryKnob), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, ValueChangedCallback, CoerceValue));
    public static readonly DependencyProperty DefaultValueProperty = DependencyProperty.Register(nameof(DefaultValue), typeof(double), typeof(RotaryKnob), new PropertyMetadata(0.0), IsFinite);
    public static readonly DependencyProperty SmallChangeProperty = DependencyProperty.Register(nameof(SmallChange), typeof(double), typeof(RotaryKnob), new PropertyMetadata(.1), value => double.IsFinite((double)value) && (double)value > 0);
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(RotaryKnob), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, LabelChanged));
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(nameof(Unit), typeof(string), typeof(RotaryKnob), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DisplayFormatProperty = DependencyProperty.Register(nameof(DisplayFormat), typeof(string), typeof(RotaryKnob), new FrameworkPropertyMetadata("0.0", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly RoutedEvent ValueChangedEvent = EventManager.RegisterRoutedEvent(nameof(ValueChanged), RoutingStrategy.Bubble, typeof(RoutedPropertyChangedEventHandler<double>), typeof(RotaryKnob));

    private bool _dragging; private Point _startPoint; private double _startValue;
    private static readonly Pen RimPen = new(ConsoleDrawing.ColorBrush("#49576A"), 1);
    private static readonly Pen ScalePen = new(ConsoleDrawing.ColorBrush("#374454"), 2.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    private static readonly Pen ValuePen = new(ConsoleDrawing.Teal, 2.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    private static readonly Pen Pointer = new(ConsoleDrawing.Foreground, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    private static readonly Brush Inner = new LinearGradientBrush(Color.FromRgb(57, 69, 85), Color.FromRgb(31, 39, 50), 90);

    public RotaryKnob()
    {
        Focusable = true; Cursor = Cursors.Arrow; SnapsToDevicePixels = true;
        AutomationProperties.SetName(this, "音频参数");
        ToolTip = "拖动调节参数；Shift 精调；双击或 Home 恢复默认。";
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double DefaultValue { get => (double)GetValue(DefaultValueProperty); set => SetValue(DefaultValueProperty, value); }
    public double SmallChange { get => (double)GetValue(SmallChangeProperty); set => SetValue(SmallChangeProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string DisplayFormat { get => (string)GetValue(DisplayFormatProperty); set => SetValue(DisplayFormatProperty, value); }
    public event RoutedPropertyChangedEventHandler<double> ValueChanged { add => AddHandler(ValueChangedEvent, value); remove => RemoveHandler(ValueChangedEvent, value); }

    protected override Size MeasureOverride(Size availableSize) => ConsoleDrawing.MeasureWithin(availableSize, 76, 86);
    protected override AutomationPeer OnCreateAutomationPeer() => new KnobAutomationPeer(this);
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing); var width = ActualWidth; var height = ActualHeight; if (width <= 18 || height <= 40) return;
        drawing.PushOpacity(IsEnabled ? 1 : .35); drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        // Reserve distinct rows for the dial, value, and label at compact strip sizes.
        var radius = Math.Max(6, Math.Min((width - 13) / 2, (height - 35) / 2)); var center = new Point(width / 2, radius + 5);
        var ratio = Math.Clamp((Value - Minimum) / Math.Max(.0000001, Maximum - Minimum), 0, 1); var angle = 135 + ratio * 270;
        drawing.DrawGeometry(null, ScalePen, Arc(center, radius, 135, 405));
        if (ratio > .0001) drawing.DrawGeometry(null, ValuePen, Arc(center, radius, 135, angle));
        drawing.DrawEllipse(Inner, RimPen, center, radius - 4, radius - 4);
        drawing.DrawLine(Pointer, PointAt(center, (radius - 4) * .4, angle), PointAt(center, (radius - 4) * .82, angle));
        string valueText; try { valueText = Value.ToString(DisplayFormat, CultureInfo.InvariantCulture); } catch (FormatException) { valueText = Value.ToString("0.0", CultureInfo.InvariantCulture); }
        if (!string.IsNullOrEmpty(Unit)) valueText += " " + Unit;
        var readout = ConsoleDrawing.Text(this, valueText, 12, ConsoleDrawing.Foreground, true);
        readout.MaxTextWidth = Math.Max(1, width - 4); readout.MaxLineCount = 1; readout.Trimming = TextTrimming.CharacterEllipsis; readout.TextAlignment = TextAlignment.Center;
        drawing.DrawText(readout, new Point(2, height - 31));
        var label = ConsoleDrawing.Text(this, Label ?? "", 11, ConsoleDrawing.Muted); label.MaxTextWidth = Math.Max(1, width - 4); label.MaxLineCount = 1; label.Trimming = TextTrimming.CharacterEllipsis; label.TextAlignment = TextAlignment.Center; drawing.DrawText(label, new Point(2, height - 16));
        if (IsKeyboardFocused) ConsoleDrawing.FocusOutline(drawing, new Rect(1, 1, width - 2, height - 2)); drawing.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e); if (!IsEnabled) return; Focus();
        if (e.ClickCount > 1) { SetCurrentValue(ValueProperty, DefaultValue); e.Handled = true; return; }
        _startValue = Value; _startPoint = e.GetPosition(this); _dragging = CaptureMouse(); e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(this); var distance = _startPoint.Y - position.Y + (position.X - _startPoint.X) * .35;
        var scale = Math.Max(.0001, Maximum - Minimum) / 180; if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) scale *= .1;
        SetCurrentValue(ValueProperty, _startValue + distance * scale); e.Handled = true;
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); if (!_dragging) return; _dragging = false; ReleaseMouseCapture(); e.Handled = true; }
    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); _dragging = false; }
    protected override void OnMouseWheel(MouseWheelEventArgs e) { base.OnMouseWheel(e); if (!IsKeyboardFocused || !IsEnabled) return; Adjust(Math.Sign(e.Delta) * SmallChange * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .1 : 1)); e.Handled = true; }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e); if (!IsEnabled) return; var step = SmallChange * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .1 : 1);
        switch (e.Key) { case Key.Up: case Key.Right: Adjust(step); break; case Key.Down: case Key.Left: Adjust(-step); break; case Key.PageUp: Adjust(step * 10); break; case Key.PageDown: Adjust(-step * 10); break; case Key.Home: SetCurrentValue(ValueProperty, DefaultValue); break; case Key.End: SetCurrentValue(ValueProperty, Maximum); break; default: return; } e.Handled = true;
    }

    private void Adjust(double amount) => SetCurrentValue(ValueProperty, Math.Round(Value + amount, 5));
    private static bool IsFinite(object value) => double.IsFinite((double)value);
    private static void LabelChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) => AutomationProperties.SetName((RotaryKnob)owner, string.IsNullOrWhiteSpace((string?)args.NewValue) ? "音频参数" : (string)args.NewValue);
    private static void RangeChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) => owner.CoerceValue(ValueProperty);
    private static object CoerceValue(DependencyObject owner, object value)
    {
        var knob = (RotaryKnob)owner; var lower = Math.Min(knob.Minimum, knob.Maximum); var upper = Math.Max(knob.Minimum, knob.Maximum);
        return double.IsFinite((double)value) ? Math.Clamp((double)value, lower, upper) : lower;
    }
    private static void ValueChangedCallback(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var knob = (RotaryKnob)owner; knob.RaiseEvent(new RoutedPropertyChangedEventArgs<double>((double)args.OldValue, (double)args.NewValue, ValueChangedEvent));
        if (UIElementAutomationPeer.FromElement(knob) is KnobAutomationPeer peer) peer.NotifyValue((double)args.OldValue, (double)args.NewValue);
    }
    private static Point PointAt(Point center, double radius, double degrees) { var angle = degrees * Math.PI / 180; return new Point(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius); }
    private static Geometry Arc(Point center, double radius, double start, double end)
    {
        var geometry = new StreamGeometry(); using (var path = geometry.Open()) { path.BeginFigure(PointAt(center, radius, start), false, false); path.ArcTo(PointAt(center, radius, end), new Size(radius, radius), 0, end - start > 180, SweepDirection.Clockwise, true, false); } geometry.Freeze(); return geometry;
    }

    private sealed class KnobAutomationPeer(RotaryKnob owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override string GetClassNameCore() => nameof(RotaryKnob); protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
        bool IRangeValueProvider.IsReadOnly => !owner.IsEnabled; double IRangeValueProvider.LargeChange => owner.SmallChange * 10; double IRangeValueProvider.SmallChange => owner.SmallChange; double IRangeValueProvider.Minimum => owner.Minimum; double IRangeValueProvider.Maximum => owner.Maximum; double IRangeValueProvider.Value => owner.Value;
        void IRangeValueProvider.SetValue(double value) { if (!owner.IsEnabled) throw new ElementNotEnabledException(); if (!double.IsFinite(value) || value < owner.Minimum || value > owner.Maximum) throw new ArgumentOutOfRangeException(nameof(value)); owner.SetCurrentValue(ValueProperty, value); }
        internal void NotifyValue(double oldValue, double newValue) => RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, oldValue, newValue);
    }
}
