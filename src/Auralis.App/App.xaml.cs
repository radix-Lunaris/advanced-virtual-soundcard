using System.IO;
using System.Text.Json;
using System.Windows;

namespace Auralis.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            if (e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
            {
                window.BeginSmokeTesting();
                var smokeInputs = OptionValue(e.Args, "--smoke-inputs");
                var smokeOutputs = OptionValue(e.Args, "--smoke-outputs");
                if (smokeInputs is not null || smokeOutputs is not null)
                    window.ConfigureSmokeChannels(int.Parse(smokeInputs ?? "3"), int.Parse(smokeOutputs ?? "3"));
                if (e.Args.Contains("--smoke-mixed-buses", StringComparer.OrdinalIgnoreCase)) window.ConfigureSmokeMixedBuses();
                if (e.Args.Contains("--smoke-layout", StringComparer.OrdinalIgnoreCase)) window.VerifyAdaptiveLayout();
                window.VerifyStartup();
                if (e.Args.Contains("--smoke-workspaces", StringComparer.OrdinalIgnoreCase)) window.VerifyWorkspaces();
                if (e.Args.Contains("--smoke-hot-configuration", StringComparer.OrdinalIgnoreCase)) await window.VerifyHotConfigurationForSmokeAsync();
                var workspace = OptionValue(e.Args, "--snapshot-workspace");
                if (workspace is not null) window.SelectWorkspaceForSmoke(workspace);
                var bank = OptionValue(e.Args, "--snapshot-bank");
                if (bank is not null) window.SelectConsoleBankForSmoke(bank);
                var snapshot = OptionValue(e.Args, "--snapshot");
                if (snapshot is not null) window.SaveSnapshot(snapshot);
                var report = OptionValue(e.Args, "--diagnostics-report");
                if (report is not null) window.WriteDiagnostics(report);
                window.DisposeForSmokeTest();
                Shutdown(0);
                return;
            }
            window.Show();
        }
        catch (Exception ex)
        {
            var logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auralis");
            Directory.CreateDirectory(logFolder);
            File.WriteAllText(Path.Combine(logFolder, "startup-error.txt"), ex.ToString());
            if (!e.Args.Contains("--smoke-test")) MessageBox.Show(ex.Message, "Auralis 无法启动", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static string? OptionValue(string[] arguments, string name)
    {
        var position = Array.FindIndex(arguments, argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
        if (position < 0) return null;
        if (position + 1 >= arguments.Length || arguments[position + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{name} 需要一个选项值。");
        return arguments[position + 1];
    }
}
