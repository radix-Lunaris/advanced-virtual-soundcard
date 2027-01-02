using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Path = System.Windows.Shapes.Path;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private const double CaptionHeight = 42;
    private Button? _maximizeWindowButton;
    private HwndSource? _shellSource;

    private void ConfigureWindowShell()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        AllowsTransparency = false;
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/auralis-32.png", UriKind.Absolute));
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = CaptionHeight,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
            NonClientFrameEdges = NonClientFrameEdges.None
        });
        SourceInitialized += (_, _) =>
        {
            _shellSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _shellSource?.AddHook(ShellWindowMessage);
        };
        Closed += (_, _) => { _shellSource?.RemoveHook(ShellWindowMessage); _shellSource = null; };
        StateChanged += (_, _) => UpdateMaximizeButton();
    }

    private UIElement BuildTitleBar()
    {
        var title = new Grid { Background = Studio.Rail, Height = CaptionHeight };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.ColumnDefinitions.Add(new ColumnDefinition());
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var identity = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(15, 0, 0, 0) };
        identity.Children.Add(new Image { Source = Icon, Width = 26, Height = 26, Margin = new Thickness(0, 0, 8, 0) });
        identity.Children.Add(Text("Auralis", 17, null, FontWeights.SemiBold));
        var version = Studio.Label("v" + AppVersion.Current, 12, Studio.Soft);
        version.Name = "ApplicationVersionLabel";
        version.Margin = new Thickness(8, 0, 0, 0);
        version.ToolTip = "当前运行的 Auralis 版本";
        AutomationProperties.SetName(version, "当前版本 " + AppVersion.Current);
        identity.Children.Add(version);
        identity.Children.Add(Studio.Divider(true)); title.Children.Add(identity);
        var section = Studio.Label("音频工作站", 13, Studio.Soft);
        Grid.SetColumn(section, 1); title.Children.Add(section);
        var files = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var menu = Studio.ActionButton("menu", "Auralis 菜单", iconOnly: true);
        var commands = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom }; var quit = new MenuItem { Header = "退出 Auralis" }; quit.Click += async (_, _) => await ExitApplicationAsync(); commands.Items.Add(quit); menu.ContextMenu = commands;
        menu.Click += (_, _) => { commands.PlacementTarget = menu; commands.IsOpen = true; }; files.Children.Add(menu); files.Children.Add(Studio.Divider(true));
        WindowChrome.SetIsHitTestVisibleInChrome(files, true); Grid.SetColumn(files, 2); title.Children.Add(files);
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        controls.Children.Add(CaptionButton("M0,5 L10,5", "最小化", () => WindowState = WindowState.Minimized));
        _maximizeWindowButton = CaptionButton("M0,0 L10,0 L10,10 L0,10 Z", "最大化", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        controls.Children.Add(_maximizeWindowButton);
        controls.Children.Add(CaptionButton("M0,0 L10,10 M10,0 L0,10", "关闭窗口并在托盘中运行", HideToTray, true));
        WindowChrome.SetIsHitTestVisibleInChrome(controls, true); Grid.SetColumn(controls, 3); title.Children.Add(controls);
        UpdateMaximizeButton();
        return title;
    }

    private static Button CaptionButton(string geometry, string label, Action click, bool close = false)
    {
        var button = new Button { Content = CaptionGlyph(geometry), ToolTip = label, Width = 42, Height = CaptionHeight, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = Cursors.Arrow, Focusable = true };
        AutomationProperties.SetName(button, label);
        var surface = new FrameworkElementFactory(typeof(Border)); surface.Name = "CaptionSurface"; surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter)); presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center); presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center); surface.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true }; hover.Setters.Add(new Setter(Border.BackgroundProperty, Brush(close ? "#B83B4B" : "#29313A"), "CaptionSurface")); template.Triggers.Add(hover);
        var pressed = new Trigger { Property = System.Windows.Controls.Button.IsPressedProperty, Value = true }; pressed.Setters.Add(new Setter(Border.BackgroundProperty, Brush(close ? "#8D303D" : "#3B4652"), "CaptionSurface")); template.Triggers.Add(pressed); button.Template = template;
        button.Click += (_, _) => click(); return button;
    }

    private static Path CaptionGlyph(string geometry) => new()
    {
        // Leave room for the stroke on all four sides of the 10-DIP geometry.
        Data = new GeometryGroup { Transform = new TranslateTransform(1, 1), Children = { Geometry.Parse(geometry) } },
        Stroke = Brush("#D7DBE0"), StrokeThickness = 1, Width = 12, Height = 12, Stretch = Stretch.None, SnapsToDevicePixels = true
    };

    private void UpdateMaximizeButton()
    {
        if (_maximizeWindowButton is null) return;
        var maximized = WindowState == WindowState.Maximized;
        _maximizeWindowButton.Content = CaptionGlyph(maximized ? "M2,0 L10,0 L10,8 M0,2 L8,2 L8,10 L0,10 Z" : "M0,0 L10,0 L10,10 L0,10 Z");
        _maximizeWindowButton.ToolTip = maximized ? "还原窗口" : "最大化";
        AutomationProperties.SetName(_maximizeWindowButton, maximized ? "还原窗口" : "最大化");
    }

    private IntPtr ShellWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0024) return IntPtr.Zero; // WM_GETMINMAXINFO keeps maximized chrome inside this monitor's work area.
        var monitor = MonitorFromWindow(window, 2);
        var info = new ShellMonitorInfo { Size = Marshal.SizeOf<ShellMonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var bounds = Marshal.PtrToStructure<ShellMinMaxInfo>(lParam); var dpi = VisualTreeHelper.GetDpi(this);
        bounds.MaxPosition = new ShellPoint { X = info.Work.Left - info.Monitor.Left, Y = info.Work.Top - info.Monitor.Top };
        bounds.MaxSize = new ShellPoint { X = info.Work.Right - info.Work.Left, Y = info.Work.Bottom - info.Work.Top };
        bounds.MinTrackSize = new ShellPoint { X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX), Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY) };
        Marshal.StructureToPtr(bounds, lParam, false); handled = true; return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private struct ShellPoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct ShellRect { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct ShellMinMaxInfo { public ShellPoint Reserved; public ShellPoint MaxSize; public ShellPoint MaxPosition; public ShellPoint MinTrackSize; public ShellPoint MaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)] private struct ShellMonitorInfo { public int Size; public ShellRect Monitor; public ShellRect Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref ShellMonitorInfo info);
}
