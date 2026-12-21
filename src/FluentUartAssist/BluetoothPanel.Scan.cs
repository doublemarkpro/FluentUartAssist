using FluentUartAssist.Core;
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
        BlePeer[] Snapshot()
        {
            lock (peers) return peers.Values.ToArray();
        }
        watcher.Received += Received;
        try
        {
            watcher.Start();
            return await PickPeerAsync(Snapshot, () => watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started);
        }
        finally
        {
            watcher.Received -= Received;
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
        }
    }

    private async Task<BlePeer?> PickPeerAsync(Func<BlePeer[]> snapshot, Func<bool> scanning)
    {
        var rows = new Dictionary<(ulong, BluetoothAddressType), ListViewItem>();
        var query = new TextBox { PlaceholderText = "按蓝牙名称筛选", VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, "蓝牙名称筛选");
        var hideUnnamed = new CheckBox { Content = "隐藏未命名设备", IsChecked = true, MinWidth = 0 };
        var filters = new Grid { ColumnDefinitions = { new(), new() { Width = GridLength.Auto } },
            ColumnSpacing = 12, Children = { query, hideUnnamed } };
        Grid.SetColumn(hideUnnamed, 1);
        var status = new TextBlock { FontSize = 13, Opacity = .8, TextWrapping = TextWrapping.Wrap };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        var empty = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Opacity = .76, IsHitTestVisible = false };
        var results = new Grid { Height = Math.Clamp(XamlRoot.Size.Height - 330, 150, 300), Children = { list, empty } };
        var body = new StackPanel { Width = Math.Min(400, XamlRoot.Size.Width - 88), Spacing = 8, Children = { filters, status, results } };
        var dialog = Dialog("扫描蓝牙设备", body, Online ? "切换设备" : "连接");
        dialog.IsPrimaryButtonEnabled = false;
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem != null;
        void RefreshResults()
        {
            var peers = snapshot();
            var filter = new BleNameFilter(query.Text, hideUnnamed.IsChecked == true);
            // Keep visible rows stable while RSSI changes. A later scan response can supply a missing name.
            foreach (var item in peers.OrderByDescending(p => p.Rssi))
            {
                var key = (item.Address, item.Type);
                if (!filter.Matches(item.Name))
                {
                    if (rows.Remove(key, out var hidden))
                    {
                        if (ReferenceEquals(list.SelectedItem, hidden)) list.SelectedItem = null;
                        list.Items.Remove(hidden);
                    }
                    continue;
                }
                if (!rows.TryGetValue(key, out var row))
                {
                    // Reserve a separate gutter for the WinUI selection indicator.
                    row = new ListViewItem
                    {
                        Padding = new Thickness(18, 6, 10, 6),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new StackPanel { Spacing = 3, Children =
                        {
                            new TextBlock { TextWrapping = TextWrapping.Wrap },
                            new TextBlock { FontSize = 12, Opacity = .78, TextTrimming = TextTrimming.CharacterEllipsis }
                        }}
                    };
                    rows.Add(key, row);
                    list.Items.Add(row);
                }
                if (Equals(row.Tag, item)) continue;
                row.Tag = item;
                var fields = ((StackPanel)row.Content).Children;
                var name = (TextBlock)fields[0];
                name.Text = item.Name.Length == 0 ? "未命名设备" : item.Name;
                ((TextBlock)fields[1]).Text = $"{item.Mac}    ·    {item.Rssi} dBm    ·    {item.Type}";
            }
            status.Text = scanning()
                ? $"正在扫描  ·  显示 {rows.Count} / {peers.Length} 台设备" + (Online ? "，切换会清空当前设备日志。" : "")
                : "扫描已停止。请确认 Windows 蓝牙已打开并允许应用访问。";
            empty.Visibility = Show(rows.Count == 0);
            empty.Text = peers.Length == 0 ? "等待设备广播…" :
                string.IsNullOrWhiteSpace(query.Text) ? "已隐藏未命名设备" : "没有匹配的蓝牙名称";
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        void Tick(object? _, object e) => RefreshResults();
        query.TextChanged += (_, _) => RefreshResults();
        hideUnnamed.Click += (_, _) => RefreshResults();
        timer.Tick += Tick;
        try
        {
            RefreshResults();
            timer.Start();
            return await ShowDialogAsync(dialog) ? (list.SelectedItem as ListViewItem)?.Tag as BlePeer : null;
        }
        finally
        {
            timer.Stop();
            timer.Tick -= Tick;
        }
    }
}
