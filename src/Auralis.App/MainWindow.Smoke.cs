using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Auralis.App.Workspaces;
using Auralis.Core;
using Auralis.Core.Network;

namespace Auralis.App;

public sealed partial class MainWindow
{
    private bool _busAddressChecksPassed;
    private bool _legacyBusMigrationChecksPassed;
    private bool _networkDraftChecksPassed;

    internal void ConfigureSmokeMixedBuses()
    {
        if (_configuration.Outputs.Count < 2) throw new InvalidOperationException("A/B 验证需要至少两条输出总线。");
        _configuration.Outputs[1].BusAddress = "B1";
        _configuration.Outputs[1].DeviceId = null;
        _configuration.Outputs[1].Exclusive = false;
        _sceneName.Text = "A/B 路由验证 · B1 虚拟录音端";
        RebuildMixer();
        ShowNotice("A/B 验证场景：A1 绑定默认播放设备；B1 自动连接同编号虚拟录音端。烟测未启动引擎。");
    }

    private void VerifyBusAddressing()
    {
        var original = _configuration; var bank = _outputBank; var selection = _selectedId;
        var inputSelection = _selectedInputId; var outputSelection = _selectedOutputId;
        var width = Width; var height = Height;
        var path = Path.Combine(Path.GetTempPath(), $"auralis-bus-smoke-{Guid.NewGuid():N}.json");
        try
        {
            VerifyLegacyBusMigration();
            VerifyNetworkDraftPreserved();
            _configuration = MixerConfiguration.CreateDefault(3, 3);
            _configuration.Outputs[1].BusAddress = "B1"; _configuration.Outputs[1].DeviceId = null; _configuration.Outputs[1].Exclusive = false;
            _outputBank = false; RebuildMixer(); VerifyStartup();
            VerifyBusLabels();
            foreach (var bus in _configuration.Outputs.Take(2))
            {
                var inputId = _configuration.Inputs[0].Id; var before = _configuration.Routes.Select(route => route.Enabled).ToArray();
                var route = Route(inputId, bus.Id); var oldValue = route.Enabled;
                var send = _sendToggles.First(item => item.Input == inputId && item.Output == bus.Id && Equals(item.Button.Content, OutputBusAddressing.GetAddress(_configuration, bus)));
                send.Button.IsChecked = !oldValue;
                if (route.Enabled == oldValue || _sendToggles.Where(item => item.Input == inputId && item.Output == bus.Id).Any(item => item.Button.IsChecked != route.Enabled))
                    throw new InvalidOperationException("A/B 发送未更新原路由及矩阵。");
                for (var index = 0; index < before.Length; index++) if (!ReferenceEquals(_configuration.Routes[index], route) && _configuration.Routes[index].Enabled != before[index])
                    throw new InvalidOperationException("发送 A/B 总线影响了其他路由。");
                send.Button.IsChecked = oldValue;
            }
            var addresses = _configuration.Outputs.Select(bus => (bus.Id, address: OutputBusAddressing.GetAddress(_configuration, bus))).ToArray();
            // This fixture verifies its explicit three-strip scene independently of host installation size.
            ProfileStore.Export(_configuration, path); var reloaded = ProfileStore.Import(path, 3, 3);
            if (!addresses.SequenceEqual(reloaded.Outputs.Select(bus => (bus.Id, OutputBusAddressing.GetAddress(reloaded, bus)))))
                throw new InvalidOperationException("A/B 地址在保存重载后发生改变。");
            var next = _configuration.Clone(); next.Outputs[1].BusAddress = "B2";
            if (!SameUiTopology(_configuration, next)) throw new InvalidOperationException("地址变化被错误视为音频设备变化。");
            ApplyExternalConfiguration(next); VerifyBusLabels();
            SwitchConsoleBank(true); VerifyBusLabels();
            // A lost-focus callback from the removed matrix must tolerate the removed destination ID.
            _configuration = MixerConfiguration.CreateDefault(3, 10); RebuildMixer();
            var staleGain = ((Grid)_routingGrid.Children.Cast<UIElement>().First(item => item is Grid && Grid.GetRow(item) == 1 && Grid.GetColumn(item) == 10)).Children.OfType<TextBox>().Single();
            ApplyExternalConfiguration(MixerConfiguration.CreateDefault(3, 3));
            staleGain.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, staleGain, _startButton) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            _busAddressChecksPassed = true;
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            _configuration = original; _outputBank = bank; _selectedId = selection; _selectedInputId = inputSelection; _selectedOutputId = outputSelection;
            RebuildMixer(); RefreshBusDependentWorkspaces(); Width = width; Height = height; ArrangeSmokeSurface();
        }
    }

    private void VerifyLegacyBusMigration()
    {
        var devices = _devices;
        try
        {
            _devices =
            [
                new AudioDeviceInfo("smoke-known-virtual-render", "Auralis Bus 02", false, true, 48000, 2, false),
                new AudioDeviceInfo("smoke-current-virtual-capture", VirtualDeviceNaming.GetBusName(2), true, true, 48000, 2, false)
            ];
            var legacy = MixerConfiguration.CreateDefault(3, 3); foreach (var bus in legacy.Outputs) bus.BusAddress = null;
            legacy.Outputs[0].DeviceId = "external"; legacy.Outputs[1].DeviceId = _devices[0].Id; legacy.Outputs[2].DeviceId = "smoke-disconnected";
            NormalizeLegacyBusAddresses(legacy);
            if (!legacy.Outputs.Select(bus => OutputBusAddressing.GetAddress(legacy, bus)).SequenceEqual(new[] { "B1", "B2", "A3" }) || !legacy.Outputs.Select(bus => bus.Id).SequenceEqual(new[] { "out-1", "out-2", "out-3" }))
                throw new InvalidOperationException("多个旧虚拟总线迁移时漏分配或改变了路由 ID。");
            if (legacy.Outputs[0].Exclusive || legacy.Outputs[1].Exclusive) throw new InvalidOperationException("旧虚拟总线迁移后没有切换为共享模式。");
            if (legacy.Outputs[1].DeviceId != "smoke-current-virtual-capture")
                throw new InvalidOperationException("旧 Bus 播放端点没有迁移到同编号录音端点。");
            legacy.Outputs[0].BusAddress = "A7"; legacy.Outputs[1].BusAddress = "B4"; legacy.Outputs[2].BusAddress = null;
            NormalizeLegacyBusAddresses(legacy);
            if (legacy.Outputs[0].BusAddress != "A7" || legacy.Outputs[1].BusAddress != "B4" || legacy.Outputs[2].BusAddress is not null)
                throw new InvalidOperationException("迁移覆盖了显式类别或未知离线设备。");
            _legacyBusMigrationChecksPassed = true;
        }
        finally { _devices = devices; }
    }

    private void VerifyNetworkDraftPreserved()
    {
        var configuration = MixerConfiguration.CreateDefault(3, 3);
        configuration.Network.Receivers.Add(new VbanReceiveStream { TargetInputId = "in-1", StreamName = "saved-rx" });
        configuration.Network.Senders.Add(new VbanSendStream { SourceBusId = "out-2", StreamName = "saved-tx" });
        using var service = new VbanService(); using var page = new NetworkWorkspace(service, () => configuration, _ => throw new InvalidOperationException("标签刷新不应提交网络配置。"));
        page.Measure(new Size(1200, 850)); page.Arrange(new Rect(0, 0, 1200, 850)); page.UpdateLayout();
        var receive = Descendants<DataGrid>(page).Single(grid => grid.ItemsSource is System.Collections.ObjectModel.ObservableCollection<VbanReceiveStream>);
        var send = Descendants<DataGrid>(page).Single(grid => grid.ItemsSource is System.Collections.ObjectModel.ObservableCollection<VbanSendStream>);
        var receiver = (VbanReceiveStream)receive.Items[0]; var sender = (VbanSendStream)send.Items[0]; var receiveSource = receive.ItemsSource; var sendSource = send.ItemsSource;
        receiver.StreamName = "unsaved-rx"; sender.StreamName = "unsaved-tx"; sender.DestinationAddress = "192.0.2.99";
        var port = Descendants<TextBox>(page).Single(editor => editor.Text == "6980"); port.Text = "7099";
        var busColumn = send.Columns.OfType<DataGridComboBoxColumn>().Single(column => column.SelectedValueBinding is System.Windows.Data.Binding { Path.Path: "SourceBusId" });
        var targets = busColumn.ItemsSource; var target = targets.Cast<object>().Single(item => Equals(item.GetType().GetProperty("Id")!.GetValue(item), "out-2"));
        configuration.Outputs[1].BusAddress = "B1"; page.RefreshBusLabels();
        if (!ReferenceEquals(receiveSource, receive.ItemsSource) || !ReferenceEquals(sendSource, send.ItemsSource) || !ReferenceEquals(targets, busColumn.ItemsSource) || receiver.StreamName != "unsaved-rx" || sender.StreamName != "unsaved-tx" || sender.DestinationAddress != "192.0.2.99" || sender.SourceBusId != "out-2" || port.Text != "7099" || target.GetType().GetProperty("Name")!.GetValue(target) is not string name || !name.StartsWith("B1", StringComparison.Ordinal))
            throw new InvalidOperationException("总线标签刷新丢失网络草稿或没有刷新地址。");
        _networkDraftChecksPassed = true;
    }

    private void VerifyBusLabels()
    {
        foreach (var bus in _configuration.Outputs)
        {
            var address = OutputBusAddressing.GetAddress(_configuration, bus);
            int column = _configuration.Outputs.IndexOf(bus) + 1;
            if (!_routingGrid.Children.OfType<TextBlock>().Any(label => Grid.GetRow(label) == 0 && Grid.GetColumn(label) == column && label.Text == address))
                throw new InvalidOperationException("矩阵地址与总线地址不一致。");
            if (_outputBank)
            {
                if (!Descendants<TextBlock>(_stripBorders[bus.Id]).Any(label => label.Text == address))
                    throw new InvalidOperationException("输出条地址与路由不一致。");
            }
            else if (_sendToggles.Where(item => item.Output == bus.Id && !Equals(item.Button.Content, "发送")).Any(item => !Equals(item.Button.Content, address)))
                throw new InvalidOperationException("发送按钮地址与路由不一致。");
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
