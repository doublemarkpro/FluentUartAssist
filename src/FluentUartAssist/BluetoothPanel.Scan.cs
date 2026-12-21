using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace FluentUartAssist;

public sealed partial class BluetoothPanel
{
    private ContentDialog Dialog(string title, object body, string primary) => new()
    {
        Title = title, Content = body, XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
        PrimaryButtonText = primary, CloseButtonText = "取消", DefaultButton = ContentDialogButton.None
    };

    private async Task<bool> ShowDialogAsync(ContentDialog dialog)
    {
        if (_closing || _dialog != null) return false;
        _dialog = dialog;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary && !_closing; }
        finally { _dialog = null; }
    }

    private async void ScanClicked(object sender, RoutedEventArgs args)
    {
        if (_closing || Busy) return;
        Scan.IsEnabled = false;
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (_closing) return;
            if (adapter?.IsLowEnergySupported != true || !adapter.IsCentralRoleSupported)
            {
                Message("未找到支持 BLE 中心角色的适配器，请检查 Windows 蓝牙设置和驱动。");
                return;
            }
            var selected = await ScanAsync();
            if (selected != null && !_closing) Connect(selected);
        }
        catch (Exception ex) { if (!_closing) Message("无法扫描蓝牙设备。" + ex.Message); }
        finally { if (!_closing) UpdateControls(); }
    }

    private async Task<BlePeer?> ScanAsync()
    {
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        var peers = new Dictionary<(ulong Address, BluetoothAddressType Type), BlePeer>();
        var rows = new Dictionary<(ulong, BluetoothAddressType), ListViewItem>();
        var status = new TextBlock { Text = "正在扫描附近的 BLE 设备…", TextWrapping = TextWrapping.Wrap };
        var list = new ListView { Height = 292, SelectionMode = ListViewSelectionMode.Single };
        var body = new StackPanel { Width = 390, Spacing = 9, Children = { status, list } };
        var dialog = Dialog("扫描蓝牙设备", body, Online ? "切换设备" : "连接");
        dialog.IsPrimaryButtonEnabled = false;
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem != null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        void Received(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            string name = e.Advertisement.LocalName.Trim();
            var key = (e.BluetoothAddress, e.BluetoothAddressType);
            lock (peers)
            {
                peers.TryGetValue(key, out var old);
                if (old == null && peers.Count >= 512) return;
                peers[key] = new(key.BluetoothAddress, key.BluetoothAddressType,
                    name.Length == 0 ? old?.Name ?? "" : name, e.RawSignalStrengthInDBm);
            }
        }
        void Tick(object? _, object e)
        {
            BlePeer[] snapshot;
            lock (peers) snapshot = peers.Values.ToArray();
            foreach (var item in snapshot.OrderByDescending(p => p.Rssi))
            {
                var key = (item.Address, item.Type);
                if (!rows.TryGetValue(key, out var row))
                {
                    row = new ListViewItem { Padding = new Thickness(6), HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    rows.Add(key, row);
                    list.Items.Add(row);
                }
                if (Equals(row.Tag, item)) continue;
                row.Tag = item;
                string name = item.Name.Length == 0 ? "未命名设备" : item.Name;
                row.Content = new StackPanel { Spacing = 2, Children =
                {
                    new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = $"{item.Mac}    ·    {item.Rssi} dBm    ·    {item.Type}", FontSize = 12, Opacity = .78 }
                }};
            }
            status.Text = watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started
                ? $"正在扫描  ·  已发现 {rows.Count} 台设备" + (Online ? "，切换会清空当前设备日志。" : "")
                : "扫描已停止。请确认 Windows 蓝牙已打开并允许应用访问。";
        }
        watcher.Received += Received;
        timer.Tick += Tick;
        try
        {
            watcher.Start();
            timer.Start();
            return await ShowDialogAsync(dialog) ? (list.SelectedItem as ListViewItem)?.Tag as BlePeer : null;
        }
        finally
        {
            timer.Stop();
            timer.Tick -= Tick;
            watcher.Received -= Received;
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
        }
    }
}
