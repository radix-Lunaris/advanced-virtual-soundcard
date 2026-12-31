using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Auralis.App.Controls;

internal static class ConsoleDrawing
{
    internal static readonly Brush Foreground = Studio.Ink;
    internal static readonly Brush Muted = Studio.Soft;
    internal static readonly Brush Teal = Studio.Mint;
    internal static readonly Brush Amber = Studio.Amber;
    internal static readonly Brush Red = ColorBrush("#EF767A");
    internal static readonly Typeface NumberTypeface = new("Segoe UI Variable Text, Segoe UI");
    internal static readonly Typeface LabelTypeface = new("Segoe UI, Microsoft YaHei UI");

    internal static Size MeasureWithin(Size availableSize, double preferredWidth, double preferredHeight) =>
        new(double.IsFinite(availableSize.Width) ? Math.Min(preferredWidth, Math.Max(0, availableSize.Width)) : preferredWidth,
            double.IsFinite(availableSize.Height) ? Math.Min(preferredHeight, Math.Max(0, availableSize.Height)) : preferredHeight);

    internal static SolidColorBrush ColorBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    internal static FormattedText Text(FrameworkElement control, string text, double size, Brush brush, bool number = false) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, number ? NumberTypeface : LabelTypeface, size, brush, VisualTreeHelper.GetDpi(control).PixelsPerDip);

    internal static void CenterText(DrawingContext drawing, FrameworkElement control, string text, double size, Brush brush, double centerX, double top, bool number = false)
    {
        var formatted = Text(control, text, size, brush, number);
        drawing.DrawText(formatted, new Point(centerX - formatted.Width / 2, top));
    }

    internal static void FocusOutline(DrawingContext drawing, Rect bounds)
    {
        var pen = new Pen(Teal, 1) { DashStyle = new DashStyle([2, 3], 0) };
        drawing.DrawRoundedRectangle(null, pen, bounds, 3, 3);
    }
}
