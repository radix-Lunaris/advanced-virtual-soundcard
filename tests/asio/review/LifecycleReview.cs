using System.Diagnostics;
using System.Reflection;
using Auralis.Core.Asio;

// Inject only a benign, already-exited process. No ASIO driver or audio endpoint opens.
static AsioHostSession CreateSession(Process process, AsioBridge bridge)
{
    var constructor = typeof(AsioHostSession).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(Process), typeof(AsioBridge) }, null)
        ?? throw new InvalidOperationException("Session review constructor was not found.");
    return (AsioHostSession)constructor.Invoke(new object[] { process, bridge });
}
static Process ExitProcess()
{
    var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
    { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
    info.ArgumentList.Add("/d"); info.ArgumentList.Add("/c"); info.ArgumentList.Add("exit 0");
    var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start benign process fixture.");
    process.WaitForExit(); return process;
}
static void MustBeDisposed(AsioBridge bridge)
{
    try { bridge.WriteRender(new float[2], 1); }
    catch (ObjectDisposedException) { return; }
    throw new InvalidOperationException("Exception path left the shared bridge open.");
}

// Simulate an independently disposed process handle: HasExited throws after RequestStop.
using (var bridge = AsioBridge.Open(@"Local\Auralis.Review.Dispose." + Guid.NewGuid().ToString("N"), 48000, 2, 2))
{
    var process = ExitProcess();
    var session = CreateSession(process, bridge);
    process.Dispose();
    bool expectedException = false;
    try { session.Dispose(); } catch (InvalidOperationException) { expectedException = true; }
    if (!expectedException) throw new InvalidOperationException("Expected process-handle failure did not occur.");
    MustBeDisposed(bridge); session.Dispose();
}
// Simulate RequestStop failing because the bridge was independently closed.
using (var bridge = AsioBridge.Open(@"Local\Auralis.Review.Stop." + Guid.NewGuid().ToString("N"), 48000, 2, 2))
{
    var process = ExitProcess();
    var session = CreateSession(process, bridge);
    bridge.Dispose();
    bool expectedException = false;
    try { session.Dispose(); } catch (ObjectDisposedException) { expectedException = true; }
    if (!expectedException) throw new InvalidOperationException("Expected RequestStop failure did not occur.");
    try { _ = process.HasExited; throw new Exception("RequestStop failure left Process undisposed."); }
    catch (InvalidOperationException) { }
    session.Dispose();
}
Console.WriteLine("PASS: Dispose finally releases bridge after process failure and Process after RequestStop failure; repeated Dispose is safe. No ASIO driver or audio endpoints opened.");
