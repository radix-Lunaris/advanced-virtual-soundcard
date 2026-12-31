using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Path = System.Windows.Shapes.Path;

namespace Auralis.App;

// Single set of 24-unit strokes. Icons inherit the button's foreground in every state.
internal static class Studio
{
    public static readonly Brush Canvas = ColorOf("#10141B"), Rail = ColorOf("#141922"), Surface = ColorOf("#1A2029"),
        Raised = ColorOf("#252E3A"), Inset = ColorOf("#12171F"), Edge = ColorOf("#303A48"),
        Ink = ColorOf("#EDF2F8"), Soft = ColorOf("#A5B1C2"), Mint = ColorOf("#64E2C4"),
        Amber = ColorOf("#F6C478"), Violet = ColorOf("#BAACFF"), Active = ColorOf("#1D3837");

    public static SolidColorBrush ColorOf(string hex)
    {
        var color = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); color.Freeze(); return color;
    }

    private static string Stroke(string key) => key switch
    {
        "console" => "M5,3 V8 M5,12 V21 M12,3 V14 M12,18 V21 M19,3 V6 M19,10 V21 M2,8 H8 V12 H2 Z M9,14 H15 V18 H9 Z M16,6 H22 V10 H16 Z",
        "routing" => "M3,4 H9 V10 H3 Z M15,14 H21 V20 H15 Z M9,7 H16 A3,3 0 0 1 19,10 V14 M15,17 H8 A3,3 0 0 1 5,14 V10",
        "channels" => "M3,7 H21 L17,3 M21,17 H3 L7,21 M9,12 H15",
        "effects" => "M2,10 V14 M6,6 V18 M10,2 V22 M14,7 V17 M18,4 V20 M22,10 V14",
        "media" => "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 M10,8 L16,12 10,16 Z",
        "network" => "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 M3,12 H21 M12,3 C6,7 6,17 12,21 C18,17 18,7 12,3",
        "asio" => "M5,5 H19 V19 H5 Z M9,9 H15 V15 H9 Z M9,2 V5 M15,2 V5 M9,19 V22 M15,19 V22 M2,9 H5 M2,15 H5 M19,9 H22 M19,15 H22",
        "control" => "M2,5 H22 V19 H2 Z M6,9 H6.5 M10,9 H10.5 M14,9 H14.5 M18,9 H18.5 M6,12 H6.5 M10,12 H10.5 M14,12 H14.5 M18,12 H18.5 M9,15 H15",
        "apps" => "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z",
        "scenes" => "M2,7 L12,2 22,7 12,12 Z M2,12 L12,17 22,12 M2,17 L12,22 22,17",
        "devices" => "M3,14 V12 A9,9 0 0 1 21,12 V14 M3,13 H8 V21 H5 A2,2 0 0 1 3,19 Z M21,13 H16 V21 H19 A2,2 0 0 0 21,19 Z",
        "open" => "M3,19 V5 H10 L12,7 H20 V10 M3,19 L6,10 H22 L19,19 Z",
        "save" => "M4,3 H16 L21,8 V21 H4 Z M8,3 V10 H16 V3 M8,21 V14 H17 V21",
        "export" => "M12,15 V3 M7,8 L12,3 17,8 M4,14 V20 H20 V14",
        "refresh" => "M3,10 A9,9 0 0 1 19,6 L21,9 M21,4 V9 H16 M21,14 A9,9 0 0 1 5,18 L3,15 M3,20 V15 H8",
        "restart" => "M4,10 A8.5,8.5 0 1 1 4,16 M3,4 V10 H9",
        "format" => "M4,5 H20 V19 H4 Z M8,9 V15 M12,9 V12 M16,9 V14",
        "down" => "M5,9 L12,16 19,9",
        "menu" => "M4,12 H5 M11.5,12 H12.5 M19,12 H20",
        "matrix" => "M3,3 H21 V21 H3 Z M3,9 H21 M3,15 H21 M9,3 V21 M15,3 V21",
        "add" => "M4,12 H20 M12,4 V20",
        "record" => "M19,12 A7,7 0 1 1 5,12 A7,7 0 1 1 19,12",
        "play" => "M6,3 L21,12 6,21 Z",
        "pause" => "M7,4 V20 M17,4 V20",
        "stop" => "M5,5 H19 V19 H5 Z",
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "未定义的界面图标")
    };

    public static FrameworkElement Icon(string key, double size = 18, Brush? color = null)
    {
        var path = new Path
        {
            Data = Geometry.Parse(Stroke(key)), StrokeThickness = key == "menu" ? 3 : 1.8,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Width = 24, Height = 24, Stretch = Stretch.None, SnapsToDevicePixels = false, UseLayoutRounding = false
        };
        if (color is not null) path.Stroke = color;
        else path.SetBinding(Path.StrokeProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1) });
        return new Viewbox { Width = size, Height = size, Child = path, VerticalAlignment = VerticalAlignment.Center };
    }

    public static UIElement SymbolLabel(string key, string caption, double size = 17, double gap = 7)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(Icon(key, size));
        if (caption.Length > 0) row.Children.Add(new TextBlock { Text = caption, Margin = new Thickness(gap, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    public static Button ActionButton(string key, string label, string? hint = null, bool iconOnly = false)
    {
        var button = new Button { Content = SymbolLabel(key, iconOnly ? "" : label, iconOnly ? 18 : 16), ToolTip = hint ?? label, Padding = new Thickness(9, 4, 9, 4) };
        AutomationProperties.SetName(button, label);
        if (iconOnly) { button.Background = Brushes.Transparent; button.BorderThickness = new Thickness(0); button.Foreground = Soft; button.Width = 36; }
        return button;
    }

    public static Border Divider(bool vertical = false) => new()
    {
        Background = Edge, Height = vertical ? 19 : 1, Width = vertical ? 1 : double.NaN,
        Margin = vertical ? new Thickness(12, 0, 12, 0) : new Thickness(10, 10, 10, 10)
    };

    public static TextBlock Label(string text, double size = 13, Brush? color = null, bool strong = false) => new()
    {
        Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center, Foreground = color ?? Ink,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis
    };

    public static DockPanel PageHeader(string title, string? detail = null, FrameworkElement? action = null)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        if (action is not null) { DockPanel.SetDock(action, Dock.Right); action.VerticalAlignment = VerticalAlignment.Center; header.Children.Add(action); }
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(Label(title, 21, strong: true));
        if (!string.IsNullOrEmpty(detail))
        {
            var hint = Label(detail, 12, Soft); hint.Margin = new Thickness(0, 5, 0, 0); hint.TextWrapping = TextWrapping.Wrap; copy.Children.Add(hint);
        }
        header.Children.Add(copy); DockPanel.SetDock(header, Dock.Top); return header;
    }

    // Allow two related sections to share a wide workspace without stretching their fields.
    public static Grid Pair(FrameworkElement first, FrameworkElement second, double breakpoint = 1060)
    {
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(second, 1); second.Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(first); panel.Children.Add(second);
        panel.SizeChanged += (_, args) =>
        {
            bool wide = args.NewSize.Width >= breakpoint;
            if (wide == (Grid.GetColumn(second) == 1)) return;
            panel.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(second, wide ? 1 : 0); Grid.SetRow(second, wide ? 0 : 1);
            second.Margin = wide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        };
        return panel;
    }

    public static Border Card(UIElement content, int padding = 16) => new()
    {
        Background = Surface, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
        Padding = new Thickness(padding), Child = content
    };
}
