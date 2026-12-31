using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Auralis.Core;

/// <summary>Per-worker 1 ms high-resolution wake timer; does not change the system timer period.</summary>
internal sealed class WasapiTiming : IDisposable
{
    private readonly SafeWaitHandle _timer;
    private bool _disposed;

    public WasapiTiming()
    {
        const uint createWaitableTimerHighResolution = 0x00000002;
        const uint timerModifyStateAndSynchronize = 0x00100002;
        _timer = CreateWaitableTimerEx(IntPtr.Zero, null, createWaitableTimerHighResolution, timerModifyStateAndSynchronize);
        if (_timer.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            _timer.Dispose();
            throw new Win32Exception(error, "不能创建高精度音频计时器；需要 Windows 10 1803 或更新版本。");
        }
    }

    public void Wait(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        // A negative due time is relative, in units of 100 ns. Re-arming this
        // one-shot timer avoids the coarse periodic-timer scheduling quantum.
        long dueTime = -10000;
        if (!SetWaitableTimerEx(_timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "设置高精度音频计时器失败。");
        uint result = WaitForSingleObject(_timer, 1000);
        if (result == 0xFFFFFFFF)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "等待音频计时器失败。");
        if (result != 0) throw new TimeoutException("高精度音频计时器未按期唤醒。");
        cancellationToken.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(SafeWaitHandle timer, ref long dueTime, int period, IntPtr completionRoutine, IntPtr completionArgument, IntPtr wakeContext, uint tolerableDelay);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
}
