using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Auralis.App.Workspaces;
using Auralis.Core;
using Auralis.Core.Control;
using Auralis.Core.Network;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var application = new Application();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation"; var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App-styles.xaml")).Root!.Element(ns + "Application.Resources")!;
            var dictionary = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), styles.Elements());
            application.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
            var configuration = MixerConfiguration.CreateDefault(); int commits = 0;
            using var engine = new AudioEngine();
            using var page = new ControlWorkspace(engine, () => configuration, value => { configuration = value; commits++; }, _ => Task.CompletedTask);
            var window = new Window { Content = page, Width = 1540, Height = 1000, Left = -10000, Top = -10000, ShowActivated = false, WindowStyle = WindowStyle.None };
            window.Show(); Pump();
            void Click(string text) => Descendants<Button>(page).Single(x => Equals(x.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("新建宏"); Click("添加操作"); Click("添加映射"); Click("添加快捷键"); Click("添加按住说话"); Click("添加反馈"); Click("应用控制配置"); Pump();
            Check(configuration.Control.Macros.Count == 1 && configuration.Control.Macros[0].Actions.Count == 2 && configuration.Control.MidiBindings.Count == 1 && configuration.Control.Hotkeys.Count == 1 && configuration.Control.PushToTalkBindings.Count == 1 && configuration.Control.Feedback.Bindings.Count == 1 && commits > 0, "Editor buttons did not persist actual configuration");
            Check(!configuration.Control.MidiEnabled && !configuration.Control.HotkeysEnabled && !configuration.Control.Feedback.Enabled, "Editor enabled native inputs without an explicit choice");
            var macro = configuration.Control.Macros[0]; macro.Actions = [new() { Kind = ControlActionKind.InputMute, TargetId = "in-1", Mode = ControlValueMode.Toggle }];
            configuration.Control.MidiBindings[0].Number = 7; page.RefreshFromConfiguration();
            page.ProcessRemoteMidi(new(MidiMessageKind.ControlChange, 1, 7, 127, 0)); Pump(); Check(configuration.Inputs[0].Muted, "Remote MIDI did not execute saved mapping");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); Pump(); Check(!configuration.Inputs[0].Muted, "PTT note press did not unmute input");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOff, 1, 60, 64, 0)); Pump(); Check(configuration.Inputs[0].Muted, "PTT note release did not restore input mute");
            configuration.Control.MidiBindings[0].Trigger = MidiTriggerMode.Press; configuration.Control.RemotePushToTalkTimeoutSeconds = 1; page.RefreshFromConfiguration();
            var localCallback = typeof(ControlWorkspace).GetMethod("QueueMidi", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(MidiMessage)])!;
            void Local(MidiMessageKind kind, int number, int value) => localCallback.Invoke(page, [new MidiMessage(kind, 1, number, value, 0)]);
            Local(MidiMessageKind.ControlChange, 7, 127); Pump(); Check(!configuration.Inputs[0].Muted, "Local MIDI press did not execute mapping");
            page.ProcessRemoteMidi(new(MidiMessageKind.ControlChange, 1, 7, 127, 0)); Pump(); Check(configuration.Inputs[0].Muted, "Remote and local MIDI shared button edge state");
            Local(MidiMessageKind.NoteOn, 60, 127); Pump(); page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); Pump();
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOff, 1, 60, 0, 0)); Pump(); Check(!configuration.Inputs[0].Muted, "Remote release interrupted a local PTT hold");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); Pump(); Task.Run(page.ReleaseRemoteMidi).GetAwaiter().GetResult(); Pump(); Check(!configuration.Inputs[0].Muted, "Remote reset interrupted a local PTT hold");
            Local(MidiMessageKind.NoteOff, 60, 0); Pump(); Check(configuration.Inputs[0].Muted, "Local PTT did not restore after remote reset");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); page.ReleaseRemoteMidi(); Pump(); Check(configuration.Inputs[0].Muted, "Remote reset allowed a previously queued press");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); Pump(); Check(!configuration.Inputs[0].Muted, "Remote PTT did not begin before timeout"); Pump(1150); Check(configuration.Inputs[0].Muted, "Missing remote release was not limited by configured PTT timeout");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); Pump(); Check(configuration.Inputs[0].Muted, "Repeated remote press bypassed the PTT timeout latch");
            page.ProcessRemoteMidi(new(MidiMessageKind.NoteOff, 1, 60, 0, 0)); page.ProcessRemoteMidi(new(MidiMessageKind.NoteOn, 1, 60, 127, 0)); Pump(); Check(!configuration.Inputs[0].Muted, "Release followed by a new press did not rearm timed-out PTT"); page.ProcessRemoteMidi(new(MidiMessageKind.NoteOff, 1, 60, 0, 0)); Pump(); Check(configuration.Inputs[0].Muted, "Rearmed PTT release failed to restore mute");
            configuration.Control.Macros[0].Name = "重载后的宏"; page.RefreshFromConfiguration(); Click("应用控制配置"); Check(configuration.Control.Macros[0].Name == "重载后的宏", "Editor overwrote replacement profile with stale controls");
            var output = args.Length > 0 ? args[0] : Path.Combine(Environment.CurrentDirectory, "artifacts", "control-populated.png");
            window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!); using (var file = File.Create(output)) { var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(file); }
            using (var registry = new GlobalHotkeyRegistry(new WindowInteropHelper(window).Handle))
            {
                registry.Register(new() { Id = 31415, MacroId = "native-smoke", Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, VirtualKey = 0x86 });
                Check(registry.TryGetMacro(GlobalHotkeyRegistry.HotkeyMessage, 31415, out var id) && id == "native-smoke", "Native hotkey registry did not retain binding");
                registry.Unregister(31415);
            }
            var remaining = new MacroDefinition { Name = "网络允许的宏", Actions = [new() { Kind = ControlActionKind.InputMute, TargetId = "in-1", Mode = ControlValueMode.Toggle }] };
            configuration.Control.Macros.Add(remaining); configuration.Network.Remote.AllowedMacroIds = [configuration.Control.Macros[0].Id, remaining.Id]; page.RefreshFromConfiguration(); Click("删除"); Click("应用控制配置");
            Check(configuration.Control.Macros.Count == 1 && configuration.Network.Remote.AllowedMacroIds.SequenceEqual([remaining.Id]), "Deleting an allowlisted macro failed to clean the remote whitelist");
            window.Content = null; using var network = new VbanService(); using var networkPage = new NetworkWorkspace(network, () => configuration, value => { configuration.Network = value; commits++; }); window.Content = networkPage; Pump();
            var adds = Descendants<Button>(networkPage).Where(x => Equals(x.Content, "添加流")).ToArray(); Check(adds.Length == 2, "Network stream editors were not rendered"); foreach (var add in adds) add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var whitelist = Descendants<ListBox>(networkPage).Single(); whitelist.SelectAll(); Descendants<Button>(networkPage).Single(x => Equals(x.Content, "保存网络配置")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
            Check(configuration.Network.Receivers.Count == 1 && configuration.Network.Senders.Count == 1 && configuration.Network.Remote.AllowedMacroIds.SequenceEqual([remaining.Id]), "Network UI did not save streams and selected macro whitelist");
            Check(!configuration.Network.Enabled && !configuration.Network.Remote.TextEnabled && !configuration.Network.Remote.MidiEnabled && !network.GetStatus().IsRunning, "Network UI enabled transport or remote control without an explicit choice");
            var replacementNetwork = configuration.Network.Clone(); replacementNetwork.BindAddress = "127.0.0.1"; replacementNetwork.Port = FreePort();
            replacementNetwork.Receivers[0].StreamName = "Reloaded-In"; replacementNetwork.Senders[0].StreamName = "Reloaded-Out"; replacementNetwork.Remote.TextStreamName = "Reloaded-Text"; replacementNetwork.Remote.MidiStreamName = "Reloaded-Midi";
            configuration.Network = replacementNetwork; configuration.Inputs[0].Name = "重载后的话筒"; configuration.Outputs[0].Name = "重载后的监听"; networkPage.RefreshFromConfiguration(); Pump();
            void NetworkClick(string text) => Descendants<Button>(networkPage).Single(x => Equals(x.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NetworkClick("保存网络配置");
            Check(configuration.Network.Receivers[0].StreamName == "Reloaded-In" && configuration.Network.Senders[0].StreamName == "Reloaded-Out" && configuration.Network.Remote.TextStreamName == "Reloaded-Text" && configuration.Network.Remote.MidiStreamName == "Reloaded-Midi" && configuration.Network.Port == replacementNetwork.Port, "Network editor overwrote replacement profile with stale values");
            var grids = Descendants<DataGrid>(networkPage).ToArray(); Check(grids.Length == 2, "Network grids were not rendered");
            var expectedOutputDisplay = $"{OutputBusAddressing.GetAddress(configuration, configuration.Outputs[0])}   {configuration.Outputs[0].Name}";
            Check(Descendants<ComboBox>(grids[0]).Any(x => x.Text == configuration.Inputs[0].Name) && Descendants<ComboBox>(grids[1]).Any(x => x.Text == expectedOutputDisplay), "Network target combo display did not refresh profile channel names and output bus addresses");
            var portEditor = Descendants<TextBox>(networkPage).Single(x => x.Text == replacementNetwork.Port.ToString()); int beforeInvalid = commits; portEditor.Text = "invalid"; NetworkClick("保存网络配置"); Pump(300);
            Check(commits == beforeInvalid && configuration.Network.Port == replacementNetwork.Port, "Invalid network port was committed");
            Check(Descendants<TextBlock>(networkPage).Any(x => x.Text.StartsWith("监听端口必须为整数。", StringComparison.Ordinal)), "Network validation notice disappeared on a status timer tick");
            portEditor.Text = replacementNetwork.Port.ToString(); NetworkClick("保存网络配置"); Pump();
            NetworkClick("启动网络音频"); Pump(300); Check(network.GetStatus().IsRunning, "Network page failed to start a loopback-only test session");
            var streamButtons = Descendants<Button>(networkPage).Where(x => Equals(x.Content, "添加流") || Equals(x.Content, "移除所选")).ToArray();
            Check(streamButtons.Length == 4 && streamButtons.All(x => !x.IsEnabled) && grids.All(x => !x.IsEnabled), "Network stream editing remained enabled during an active session");
            NetworkClick("停止"); Pump(300); Check(!network.GetStatus().IsRunning && streamButtons.All(x => x.IsEnabled), "Network session stop did not restore stream editing");
            window.UpdateLayout(); var networkBitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); networkBitmap.Render(window); var networkOutput = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "network-populated.png"); using (var file = File.Create(networkOutput)) { var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(networkBitmap)); encoder.Save(file); }
            page.Dispose(); window.Close(); application.Shutdown();
            Console.WriteLine("PASS Actual WPF controls, saved macros, local/remote MIDI isolation, PTT release/reset/timeout, profile reload, allowlist cleanup, native hotkey register/unregister, network streams/whitelist/profile target display, persistent validation notices, active-session edit guards, and populated renders.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static int FreePort() { using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)socket.Client.LocalEndPoint!).Port; }
    private static void Pump(int milliseconds = 100) { var frame = new DispatcherFrame(); var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) }; timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; }; timer.Start(); Dispatcher.PushFrame(frame); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); if (child is T found) yield return found; foreach (var descendant in Descendants<T>(child)) yield return descendant; } }
}
