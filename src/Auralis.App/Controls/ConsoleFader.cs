using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Auralis.App.Controls;

/// <summary>A long-throw gain control; double-click or Home restores unity gain.</summary>
public sealed class ConsoleFader : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ConsoleFader),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, ValueChangedCallback, CoerceValue));
    public static readonly RoutedEvent ValueChangedEvent = EventManager.RegisterRoutedEvent(
        nameof(ValueChanged), RoutingStrategy.Bubble, typeof(RoutedPropertyChangedEventHandler<double>), typeof(ConsoleFader));

    private bool _dragging;
    private Point _dragStart;
    private double _valueStart;
    private static readonly Brush Well = ConsoleDrawing.ColorBrush("#080C11");
    private static readonly Pen WellEdge = new(ConsoleDrawing.ColorBrush("#303A47"), 1);
    private static readonly Brush Fill = ConsoleDrawing.ColorBrush("#4BB7A1");
    private static readonly Pen Tick = new(ConsoleDrawing.ColorBrush("#465366"), 1);
    private static readonly Pen UnityTick = new(ConsoleDrawing.Teal, 1.4);
    private static readonly Brush Thumb = new LinearGradientBrush(
        new GradientStopCollection { new(Color.FromRgb(239, 246, 252), 0), new(Color.FromRgb(187, 200, 214), .48),
            new(Color.FromRgb(152, 169, 186), .52), new(Color.FromRgb(211, 223, 234), 1) }, new Point(0, 0), new Point(0, 1));
    private static readonly Pen Notch = new(ConsoleDrawing.ColorBrush("#263847"), 2);
    private static readonly Pen Bevel = new(ConsoleDrawing.ColorBrush("#E5F0F5"), .7);

    public ConsoleFader()
    {
        Focusable = true; Cursor = Cursors.Arrow; SnapsToDevicePixels = true;
        AutomationProperties.SetName(this, "通道增益");
        ToolTip = "拖动调节增益；Shift 精调；双击或 Home 恢复 0 dB。";
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public event RoutedPropertyChangedEventHandler<double> ValueChanged { add => AddHandler(ValueChangedEvent, value); remove => RemoveHandler(ValueChangedEvent, value); }

    protected override Size MeasureOverride(Size availableSize) => ConsoleDrawing.MeasureWithin(availableSize, 86, 160);
    protected override AutomationPeer OnCreateAutomationPeer() => new ConsoleFaderAutomationPeer(this);
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var width = ActualWidth; var height = ActualHeight;
        if (width <= 0 || height <= 35) return;
        drawing.PushOpacity(IsEnabled ? 1 : .38);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        var top = 10.0; var bottom = height - 31; var axis = Math.Max(40, width * .65);
        drawing.DrawRoundedRectangle(Well, WellEdge, new Rect(axis - 4, top - 2, 8, bottom - top + 4), 3, 3);
        var valueY = ToY(Value);
        drawing.DrawRectangle(Fill, null, new Rect(axis - 1.5, valueY, 3, Math.Max(0, bottom - valueY)));
        foreach (var tick in height < 215 ? new[] { 12, 0, -12, -24, -36, -48, -60 } : new[] { 12, 6, 0, -6, -12, -24, -36, -48, -60 })
        {
            var y = ToY(tick);
            drawing.DrawLine(tick == 0 ? UnityTick : Tick, new Point(axis - 16, y), new Point(axis - 7, y));
            drawing.DrawLine(tick == 0 ? UnityTick : Tick, new Point(axis + 7, y), new Point(axis + (tick == 0 ? 18 : 12), y));
            var label = ConsoleDrawing.Text(this, tick > 0 ? $"+{tick}" : tick.ToString(CultureInfo.InvariantCulture), 10.5, tick == 0 ? ConsoleDrawing.Teal : ConsoleDrawing.Muted, true);
            drawing.DrawText(label, new Point(axis - 23 - label.Width, y - label.Height / 2));
        }
        drawing.DrawRoundedRectangle(Well, null, new Rect(axis - 19, valueY - 7, 38, 21), 5, 5);
        drawing.DrawRoundedRectangle(Thumb, Bevel, new Rect(axis - 18, valueY - 10, 36, 20), 4, 4);
        drawing.DrawLine(Notch, new Point(axis - 18, valueY), new Point(axis + 18, valueY));
        var gain = Value.ToString("+0.0;−0.0;0.0", CultureInfo.InvariantCulture) + " dB";
        ConsoleDrawing.CenterText(drawing, this, gain, 13, IsKeyboardFocused ? ConsoleDrawing.Teal : ConsoleDrawing.Foreground, axis, height - 22, true);
        if (IsKeyboardFocused) ConsoleDrawing.FocusOutline(drawing, new Rect(1, 1, Math.Max(0, width - 2), Math.Max(0, height - 2)));
        drawing.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e); if (!IsEnabled) return; Focus();
        if (e.ClickCount > 1) { SetCurrentValue(ValueProperty, 0.0); e.Handled = true; return; }
        _dragging = CaptureMouse(); _dragStart = e.GetPosition(this);
        if (Math.Abs(_dragStart.Y - ToY(Value)) > 14 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) SetCurrentValue(ValueProperty, FromY(_dragStart.Y));
        _valueStart = Value; e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = (_dragStart.Y - e.GetPosition(this).Y) / Math.Max(1, ActualHeight - 41) * 72;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) delta *= .1;
        SetCurrentValue(ValueProperty, Math.Round(_valueStart + delta, 2)); e.Handled = true;
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); if (!_dragging) return; _dragging = false; ReleaseMouseCapture(); e.Handled = true; }
    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); _dragging = false; }
    protected override void OnMouseWheel(MouseWheelEventArgs e) { base.OnMouseWheel(e); if (!IsKeyboardFocused || !IsEnabled) return; Adjust(Math.Sign(e.Delta) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .1 : .5)); e.Handled = true; }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e); if (!IsEnabled) return; var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .1 : .5;
        switch (e.Key) { case Key.Up: case Key.Right: Adjust(step); break; case Key.Down: case Key.Left: Adjust(-step); break; case Key.PageUp: Adjust(3); break; case Key.PageDown: Adjust(-3); break; case Key.Home: SetCurrentValue(ValueProperty, 0.0); break; case Key.End: SetCurrentValue(ValueProperty, -60.0); break; default: return; }
        e.Handled = true;
    }

    private void Adjust(double amount) => SetCurrentValue(ValueProperty, Math.Round(Value + amount, 2));
    private double ToY(double value) => 10 + (12 - value) / 72 * Math.Max(1, ActualHeight - 41);
    private double FromY(double y) => Math.Clamp(12 - (y - 10) / Math.Max(1, ActualHeight - 41) * 72, -60, 12);
    private static object CoerceValue(DependencyObject owner, object value) => double.IsFinite((double)value) ? Math.Clamp((double)value, -60, 12) : 0.0;
    private static void ValueChangedCallback(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var control = (ConsoleFader)owner;
        control.RaiseEvent(new RoutedPropertyChangedEventArgs<double>((double)args.OldValue, (double)args.NewValue, ValueChangedEvent));
        if (UIElementAutomationPeer.FromElement(control) is ConsoleFaderAutomationPeer peer) peer.NotifyValue((double)args.OldValue, (double)args.NewValue);
    }

    private sealed class ConsoleFaderAutomationPeer(ConsoleFader owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override string GetClassNameCore() => nameof(ConsoleFader);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
        bool IRangeValueProvider.IsReadOnly => !owner.IsEnabled; double IRangeValueProvider.LargeChange => 3; double IRangeValueProvider.SmallChange => .5; double IRangeValueProvider.Minimum => -60; double IRangeValueProvider.Maximum => 12; double IRangeValueProvider.Value => owner.Value;
        void IRangeValueProvider.SetValue(double value) { if (!owner.IsEnabled) throw new ElementNotEnabledException(); if (!double.IsFinite(value) || value is < -60 or > 12) throw new ArgumentOutOfRangeException(nameof(value)); owner.SetCurrentValue(ValueProperty, value); }
        internal void NotifyValue(double oldValue, double newValue) => RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, oldValue, newValue);
    }
}
