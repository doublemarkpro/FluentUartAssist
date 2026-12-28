using System.Collections.ObjectModel;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    // The connection queue keeps rolling while the user reads an independent, bounded snapshot.
    private ObservableCollection<MqttMessage> _mqttRows = [];
    private MqttMessage[] _mqttSnapshot = [];
    private MqttMessage? _mqttSelected;
    private MqttJsonDocument? _mqttJson;
    private string _mqttDisplay = "";
    private int _mqttFormat = -1;
    private long _mqttPending;
    private bool _netMqtt;
    private bool ShowingMqtt => _networkLog.Count > 0 ? _netMqtt : NetKind == NetworkMode.Mqtt;
    private bool MqttPaused => NetFreeze.IsChecked == true || _mqttSelected != null;

    private void InitializeMqttLog()
    {
        MqttList.ItemsSource = _mqttRows;
        MqttDirection.ItemsSource = new[] { "全部", "接收", "发送" };
        MqttDirection.SelectedIndex = 0;
        MqttView.ItemsSource = new[] { "字段解析", "JSON 缩进", "原文" };
        MqttView.SelectedIndex = 0;
        MqttView.SelectionChanged += (_, _) => ShowMqttContent();
        MqttDirection.SelectionChanged += (_, _) => RefreshMqtt(false);
        MqttSearch.TextChanged += (_, _) => RefreshMqtt(false);
        NetFreeze.Checked += (_, _) => UpdateMqttFooter();
        NetFreeze.Unchecked += (_, _) => UpdateMqttFooter();
        MqttList.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(MqttList).Properties.MouseWheelDelta > 0 &&
                FindScroll(MqttList) is { ScrollableHeight: > 0 }) NetFreeze.IsChecked = true;
        }), true);
        MqttDetail.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            e.Handled = true;
            BackToMessages(this, new());
        };
    }

    private void SetNetworkLogLayout()
    {
        bool mqtt = ShowingMqtt, detail = _mqttSelected != null;
        NetStatus.Visibility = NetLog.Visibility = ShowFlash(!mqtt);
        MqttList.Visibility = MqttFilters.Visibility = ShowFlash(mqtt && !detail);
        MqttDetail.Visibility = MqttNav.Visibility = ShowFlash(detail);
        NetFreeze.Visibility = ShowFlash(!detail);
        NetParse.Content = detail ? "此条 → 协议解析" : "最近 RX → 协议解析";
        NetParse.IsEnabled = !mqtt || (detail ? _mqttSelected!.Entry.Bytes : _netLatest) is { Length: > 0 };
        ToolTipService.SetToolTip(NetParse, mqtt ? (detail ? "使用这条消息的原始字节" : "使用当前列表最后一条接收消息的原始字节")
            : "复制最后一个接收块到解析框，TCP 读取块可能只包含部分帧");
        ToolTipService.SetToolTip(NetCopy, mqtt ? (detail ? "字段视图复制完整 JSON，文本视图复制选中文字或全文" : "复制当前筛选结果，包含时间、方向、主题和完整正文")
            : "复制选中文字或全部日志");
        ToolTipService.SetToolTip(NetHint, mqtt ? "MQTT 3.1.1 · QoS 0 · 更换订阅主题需重新连接" : null);
        if (!mqtt)
        {
            NetHint.Text = NetKind switch
            {
                NetworkMode.Mqtt => "更换订阅主题需重新连接",
                NetworkMode.Server => "最多 32 个客户端   ·   端口 0 自动分配",
                NetworkMode.Udp => "本机端口填 0 自动分配   ·   每次发送一个数据报",
                _ => "TCP 按接收块显示   ·   选中文字可冻结显示"
            };
        }
        UpdateMqttFooter();
    }

    private void UpdateMqttFooter()
    {
        MqttFollow.Visibility = ShowFlash(ShowingMqtt && MqttPaused && (_mqttPending > 0 || _mqttSelected == null));
        if (!ShowingMqtt) return;
        MqttFollow.Content = _mqttPending > 0 ? $"↓ {_mqttPending:N0} 条新消息" : "↓ 回到最新";
        string status = NetStatus.Text;
        if (_mqttRows.Count != _mqttSnapshot.Length) status += $"    ·    匹配 {_mqttRows.Count} / {_mqttSnapshot.Length}";
        NetHint.Text = status;
    }

    private void ClearMqttLog()
    {
        _netMqtt = NetKind == NetworkMode.Mqtt;
        _mqttSelected = null;
        _mqttJson = null;
        MqttFields.ItemsSource = null;
        _mqttPending = 0;
        _mqttSnapshot = [];
        _mqttRows.Clear();
        _mqttDisplay = MqttText.Text = MqttSearch.Text = "";
        MqttDirection.SelectedIndex = 0;
        MqttNoMatches.Visibility = Visibility.Collapsed;
        SetNetworkLogLayout();
    }

    private MqttMessage DecodeMqtt(NetworkEvent entry) => new(entry,
        NetFormat.SelectedIndex == 2 ? WireFormat.Hex : WireFormat.Text,
        NetFormat.SelectedIndex == 1 ? Charset.Gbk : Charset.Utf8);

    private void RefreshMqtt(bool takeLatest)
    {
        if (!ShowingMqtt) return;
        if (_mqttSelected != null)
        {
            DisplayMessage(_mqttSelected);
            return;
        }
        bool reformat = _mqttFormat != NetFormat.SelectedIndex;
        if (takeLatest)
        {
            _mqttPending = 0;
            // Reuse decoded text for retained events, including identical repeated publishes.
            var cache = new Dictionary<NetworkEvent, MqttMessage>(ReferenceEqualityComparer.Instance);
            if (!reformat)
                foreach (var row in _mqttSnapshot) cache[row.Entry] = row;
            _mqttSnapshot = _networkLog.Select(e => cache.TryGetValue(e, out var row) ? row : DecodeMqtt(e)).ToArray();
        }
        else if (reformat) _mqttSnapshot = _mqttSnapshot.Select(row => DecodeMqtt(row.Entry)).ToArray();
        _mqttFormat = NetFormat.SelectedIndex;
        Direction? direction = MqttDirection.SelectedIndex switch { 1 => Direction.RX, 2 => Direction.TX, _ => null };
        string query = MqttSearch.Text.Trim();
        var rows = _mqttSnapshot.Where(row => row.Matches(direction, query)).ToArray();
        _netLatest = rows.LastOrDefault(row => row.IsReceive)?.Entry.Bytes;
        NetParse.IsEnabled = _netLatest is { Length: > 0 };
        NetEmpty.Visibility = ShowFlash(_mqttSnapshot.Length == 0);
        MqttNoMatches.Visibility = ShowFlash(_mqttSnapshot.Length > 0 && rows.Length == 0);
        UpdateMqttRows(rows);
        UpdateMqttFooter();
    }

    private void UpdateMqttRows(MqttMessage[] rows)
    {
        // Usually only the tail changes. Avoid rebuilding every visible item on each network tick.
        if (rows.Length == 0) { _mqttRows.Clear(); return; }
        int first = _mqttRows.IndexOf(rows[0]);
        int keep = 0;
        while (first >= 0 && keep < rows.Length && first + keep < _mqttRows.Count &&
               rows[keep] == _mqttRows[first + keep]) keep++;
        if (_mqttRows.Count + rows.Length - 2 * keep > 32)
        {
            // Feed a burst to the virtualized list in one operation.
            _mqttRows = new(rows);
            MqttList.ItemsSource = _mqttRows;
        }
        else
        {
            for (int i = 0; i < first; i++) _mqttRows.RemoveAt(0);
            while (_mqttRows.Count > keep) _mqttRows.RemoveAt(_mqttRows.Count - 1);
            for (int i = keep; i < rows.Length; i++) _mqttRows.Add(rows[i]);
        }
        if (!MqttPaused) MqttList.ScrollIntoView(rows[^1]);
    }

    private void OpenMessage(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MqttMessage row) return;
        MqttView.SelectedIndex = 0;
        DisplayMessage(row);
    }

    private void DisplayMessage(MqttMessage row)
    {
        _mqttSelected = row;
        int index = _mqttRows.IndexOf(row);
        MqttPosition.Text = $"{index + 1} / {_mqttRows.Count}";
        MqttPrevious.IsEnabled = index > 0;
        MqttNext.IsEnabled = index + 1 < _mqttRows.Count;
        MqttTime.Text = $"{row.Entry.Direction?.ToString() ?? "提示"}   {row.Time}";
        MqttTopic.Text = row.Topic;
        ToolTipService.SetToolTip(MqttTopic, row.Topic);
        MqttSize.Text = row.Size;
        var message = _mqttFormat == NetFormat.SelectedIndex ? row : DecodeMqtt(row.Entry);
        _mqttJson = message.ParseJson();
        MqttView.Visibility = ShowFlash(_mqttJson != null);
        SetNetworkLogLayout();
        ShowMqttContent();
    }

    private void SetMqttText(string value)
    {
        // WinUI normalizes line endings in TextBox.Text. Keep a copy for whole-message copying.
        _mqttDisplay = value;
        MqttText.Text = value;
        MqttText.Select(0, 0);
        FindScroll(MqttText)?.ChangeView(null, 0, null, true);
    }

    private void ShowMqttContent()
    {
        if (_mqttSelected == null) return;
        bool fields = _mqttJson != null && MqttView.SelectedIndex == 0;
        MqttFields.Visibility = ShowFlash(fields);
        MqttText.Visibility = ShowFlash(!fields);
        if (fields)
        {
            SetMqttText("");
            ShowMqttFields();
        }
        else
        {
            MqttFields.ItemsSource = null;
            SetMqttText(_mqttJson != null && MqttView.SelectedIndex == 1 ? _mqttJson.Formatted : DecodeMqtt(_mqttSelected.Entry).Body);
        }
    }

    private void StepMessage(object sender, RoutedEventArgs args)
    {
        if (_mqttSelected == null) return;
        int index = _mqttRows.IndexOf(_mqttSelected) + (ReferenceEquals(sender, MqttPrevious) ? -1 : 1);
        if (index >= 0 && index < _mqttRows.Count) DisplayMessage(_mqttRows[index]);
    }

    private void BackToMessages(object sender, RoutedEventArgs args)
    {
        if (_mqttSelected is not { } selected) return;
        _mqttSelected = null;
        _mqttJson = null;
        MqttFields.ItemsSource = null;
        _mqttDisplay = MqttText.Text = "";
        if (_mqttPending > 0) NetFreeze.IsChecked = true;
        SetNetworkLogLayout();
        if (_mqttFormat != NetFormat.SelectedIndex) RefreshMqtt(false);
        else MqttList.ScrollIntoView(selected);
    }

    private void FollowMqtt(object sender, RoutedEventArgs args)
    {
        BackToMessages(sender, args);
        NetFreeze.IsChecked = false;
        RefreshMqtt(true);
    }

    private void CopyMqttView()
    {
        if (_mqttSelected == null) CopyValue(string.Join("\r\n", _mqttRows.Select(row => row.LogLine)));
        else if (_mqttJson != null && MqttView.SelectedIndex == 0) CopyValue(_mqttJson.Formatted);
        else CopyValue(MqttText.SelectionLength > 0 ? MqttText.SelectedText : _mqttDisplay);
    }

    private void CopyMqttBody(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MqttMessage row }) CopyValue(row.Body);
    }

    private void MqttContext(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MqttMessage row } target) return;
        e.Handled = true;
        var menu = new MenuFlyout();
        void Add(string label, Action action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (row.Body.Length > 0) Add("复制正文", () => CopyValue(row.Body));
        if (row.Topic.Length > 0) Add("复制主题", () => CopyValue(row.Entry.Endpoint));
        Add("复制整条", () => CopyValue(row.LogLine));
        if (row.Entry.Bytes.Length > 0)
        {
            Add("复制 HEX", () => CopyValue(Packet.FormatHex(row.Entry.Bytes)));
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("此条 → 协议解析", () => TransferNetworkData(row.Entry.Bytes));
        }
        if (e.TryGetPosition(target, out var point)) menu.ShowAt(target, point);
        else menu.ShowAt(target);
    }
}
