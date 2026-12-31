# Imported by the installer. No process is touched until Stop-AuralisForUpgrade is called.
function Stop-AuralisForUpgrade {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$InstallPath,
        [ValidateRange(1, 60)][int]$TimeoutSeconds = 20
    )
    $taskExecutable = [IO.Path]::GetFullPath((Join-Path $InstallPath 'app\Auralis.exe'))
    if (-not ('Auralis.Upgrade.ProcessCloser' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Auralis.Upgrade
{
    public static class ProcessCloser
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct UniqueProcess
        {
            public uint ProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME StartTime;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint session, uint files, string[] fileNames, uint apps, UniqueProcess[] processes, uint services, string[] serviceNames);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmShutdown(uint session, uint flags, IntPtr callback);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint session);

        // The list contains only our exact executable path and PID creation times.
        // No files/services, dependencies, or broad image-name matches are registered.
        private static List<Process> FindTargets(string executable)
        {
            List<Process> result = new List<Process>();
            try
            {
                foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
                {
                    bool keep = false;
                    try
                    {
                        if (process.HasExited) continue;
                        string actual = process.MainModule.FileName;
                        if (!String.Equals(Path.GetFullPath(actual), executable, StringComparison.OrdinalIgnoreCase)) continue;
                        result.Add(process);
                        keep = true;
                    }
                    catch (InvalidOperationException) { } // Process exited during enumeration.
                    catch (Win32Exception error)
                    {
                        try { if (process.HasExited) continue; } catch (InvalidOperationException) { continue; }
                        throw new IOException("Unable to verify the running Auralis process. Exit Auralis from its tray menu and retry.", error);
                    }
                    finally { if (!keep) process.Dispose(); }
                }
                return result;
            }
            catch { foreach (Process process in result) process.Dispose(); throw; }
        }

        public static int Stop(string executable, int timeoutMilliseconds)
        {
            executable = Path.GetFullPath(executable);
            List<Process> targets = FindTargets(executable);
            uint session = 0;
            bool started = false;
            try
            {
                if (targets.Count == 0) return 0;
                List<UniqueProcess> identities = new List<UniqueProcess>();
                foreach (Process process in targets)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        long time = process.StartTime.ToUniversalTime().ToFileTimeUtc();
                        UniqueProcess identity = new UniqueProcess();
                        identity.ProcessId = (uint)process.Id;
                        identity.StartTime.dwLowDateTime = unchecked((int)time);
                        identity.StartTime.dwHighDateTime = (int)(time >> 32);
                        identities.Add(identity);
                    }
                    catch (InvalidOperationException) { }
                }
                if (identities.Count == 0) return 0;
                Check(RmStartSession(out session, 0, new StringBuilder(33)), "start the application update session");
                started = true;
                Check(RmRegisterResources(session, 0, null, (uint)identities.Count, identities.ToArray(), 0, null), "register Auralis for a normal exit");
                // Zero excludes RmForceShutdown. Windows sends the normal session-ending
                // notification understood by 0.3.3, unlike WM_CLOSE which hides to tray.
                int shutdown = RmShutdown(session, 0, IntPtr.Zero);
                if (shutdown != 0)
                {
                    // An application can have completed its exit while RM reports a
                    // now-stale status. Only accept this when every original PID exited.
                    bool allExited = true;
                    foreach (Process process in targets) if (!process.HasExited) allExited = false;
                    if (!allExited) Check(shutdown, "close Auralis normally; exit it from the tray menu and retry");
                }
                Stopwatch wait = Stopwatch.StartNew();
                foreach (Process process in targets)
                {
                    int remaining = Math.Max(0, timeoutMilliseconds - (int)Math.Min(timeoutMilliseconds, wait.ElapsedMilliseconds));
                    if (!process.HasExited && !process.WaitForExit(remaining))
                        throw new IOException("Auralis has not completed its normal exit. The existing installation was kept; exit it from the tray menu and retry.");
                }
                // Catch a new instance started during shutdown before the caller swaps files.
                List<Process> remainingTargets = FindTargets(executable);
                try
                {
                    if (remainingTargets.Count != 0)
                        throw new IOException("Auralis was started again during the update. The existing installation was kept; exit it and retry.");
                }
                finally { foreach (Process process in remainingTargets) process.Dispose(); }
                return identities.Count;
            }
            finally
            {
                if (started) RmEndSession(session);
                foreach (Process process in targets) process.Dispose();
            }
        }

        private static void Check(int error, string operation)
        {
            if (error != 0) throw new IOException("Unable to " + operation + " (Windows " + error + "): " + new Win32Exception(error).Message);
        }
    }
}
'@ -ErrorAction Stop
    }
    Write-Verbose ("Requesting a normal exit for the installed executable: {0}" -f $taskExecutable)
    $taskStopped = [Auralis.Upgrade.ProcessCloser]::Stop($taskExecutable, $TimeoutSeconds * 1000)
    return [pscustomobject]@{ StoppedCount = $taskStopped }
}
