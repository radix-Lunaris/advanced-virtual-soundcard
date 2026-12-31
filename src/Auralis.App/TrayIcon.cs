using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace Auralis.App;

/// <summary>One shell notification icon, owned and removed by the main window.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 77;
    private readonly HwndSource _source;
    private readonly Action _restore;
    private readonly ContextMenu _menu;
    private readonly uint _taskbarCreated;
    private NotifyIconData _data;
    private nint _icon;
    private bool _disposed;
    public bool IsAvailable { get; private set; }

    public TrayIcon(Window owner, string iconPath, Action restore, Func<Task> restart, Func<Task> exit)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(owner).Handle)
            ?? throw new InvalidOperationException("窗口句柄尚未创建。");
        _restore = restore;
        _icon = LoadImage(0, iconPath, 1, 32, 32, 0x10);
        if (_icon == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法载入托盘图标。");
        _menu = new ContextMenu();
        var open = new MenuItem { Header = "打开控制台", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => restore();
        var reset = new MenuItem { Header = "重启音频引擎" };
        reset.Click += async (_, _) => await restart();
        var quit = new MenuItem { Header = "退出 Auralis" };
        quit.Click += async (_, _) => await exit();
        _menu.Items.Add(open); _menu.Items.Add(reset); _menu.Items.Add(new Separator()); _menu.Items.Add(quit);
        _data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _source.Handle, Id = 1,
            Flags = 1 | 2 | 4 | 0x80, Callback = CallbackMessage, Icon = _icon,
            Tip = "Auralis · 音频控制台", Info = "", InfoTitle = ""
        };
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _source.AddHook(WindowMessage);
        AddToShell();
    }

    public void UpdateStatus(string text)
    {
        if (_disposed) return;
        _data.Tip = text.Length > 127 ? text[..127] : text;
        if (!IsAvailable) AddToShell();
        else if (!ShellNotifyIcon(1, ref _data)) IsAvailable = false;
    }

    private void AddToShell()
    {
        IsAvailable = ShellNotifyIcon(0, ref _data);
        if (!IsAvailable) return;
        _data.VersionOrTimeout = 4;
        ShellNotifyIcon(4, ref _data);
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if ((uint)message == _taskbarCreated) { IsAvailable = false; AddToShell(); }
        if (message != CallbackMessage) return 0;
        var action = (int)((long)lParam & 0xffff);
        if (action is 0x203 or 0x400 or 0x401 or 0x405) _restore();
        else if (action is 0x205 or 0x7b)
        {
            // Foreground ownership lets Escape and clicks outside dismiss the popup normally.
            SetForegroundWindow(hwnd);
            _menu.Placement = PlacementMode.MousePoint;
            _menu.IsOpen = true;
        }
        handled = true;
        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _menu.IsOpen = false;
        ShellNotifyIcon(2, ref _data); IsAvailable = false;
        _source.RemoveHook(WindowMessage);
        if (_icon != 0) { DestroyIcon(_icon); _icon = 0; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size; public nint Window; public uint Id; public uint Flags; public uint Callback; public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State; public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags; public Guid Guid; public nint BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
}
