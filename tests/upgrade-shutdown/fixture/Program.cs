using System.IO;
using System.Windows;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 2) return;
        string state = args[0];
        bool refuse = args[1] == "refuse";
        bool allowClose = false;
        var app = new Application();
        var window = new Window { Width = 180, Height = 100, ShowInTaskbar = false, WindowStyle = WindowStyle.ToolWindow, Title = "Isolated Auralis upgrade fixture" };
        app.SessionEnding += (_, e) =>
        {
            File.AppendAllText(state, "session-ending\n");
            if (refuse) { e.Cancel = true; return; }
            allowClose = true;
            File.AppendAllText(state, "profile-saved\n");
        };
        window.Closing += (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            window.Hide();
            File.AppendAllText(state, "close-hidden-to-tray\n");
        };
        app.Exit += (_, _) => File.AppendAllText(state, "exited\n");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += (_, _) => { if (File.Exists(state + ".exit")) { allowClose = true; app.Shutdown(); } };
        window.Loaded += (_, _) =>
        {
            timer.Start();
            // Mirrors 0.3.3: the close action preserves the process in the tray.
            window.Close();
            File.AppendAllText(state, "ready\n");
        };
        app.Run(window);
    }
}
