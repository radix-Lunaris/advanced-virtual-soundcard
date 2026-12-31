using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Auralis.Core.Control;

/// <summary>The host must create, register and dispose this registry on its window thread and forward WM_HOTKEY.</summary>
public sealed class GlobalHotkeyRegistry : IDisposable
{
    public const int HotkeyMessage = 0x0312;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly nint _window;
    private readonly Dictionary<int, string> _macros = [];
    private bool _disposed;
    public GlobalHotkeyRegistry(nint window)
    {
        if (window == 0 || !IsWindow(window)) throw new ArgumentException("全局快捷键需要有效的宿主窗口。", nameof(window));
        _window = window;
    }
    public void Register(HotkeyBinding binding)
    {
        CheckOwner();
        ArgumentNullException.ThrowIfNull(binding); binding.Validate();
        if (!binding.Enabled) return;
        if (_macros.ContainsKey(binding.Id)) throw new InvalidOperationException("该快捷键 ID 已注册。");
        if (!RegisterHotKey(_window, binding.Id, (uint)binding.Modifiers | 0x4000, binding.VirtualKey))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "注册全局快捷键失败，可能已被其他程序占用。");
        _macros.Add(binding.Id, binding.MacroId);
    }
    public bool TryGetMacro(int message, nint wParam, out string? macroId)
    {
        CheckOwner();
        macroId = null;
        return message == HotkeyMessage && _macros.TryGetValue((int)wParam, out macroId);
    }
    public void Unregister(int id)
    {
        CheckOwner();
        if (!_macros.ContainsKey(id)) return;
        if (!UnregisterHotKey(_window, id)) throw new Win32Exception(Marshal.GetLastWin32Error(), "注销全局快捷键失败。");
        _macros.Remove(id);
    }
    private void CheckOwner()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Environment.CurrentManagedThreadId != _owner) throw new InvalidOperationException("全局快捷键必须由宿主窗口线程操作。");
    }
    public void Dispose()
    {
        if (_disposed) return;
        CheckOwner();
        foreach (int id in _macros.Keys) UnregisterHotKey(_window, id);
        _macros.Clear(); _disposed = true;
    }
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint window);
}
