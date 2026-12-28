using System.Net;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private NetworkSession? _network;
    private CancellationTokenSource? _netCancel;
    private Task _netLifetime = Task.CompletedTask;
    private readonly Queue<NetworkEvent> _networkLog = [];
    private int _netBytes;
    private long _netAt;
    private bool _netDirty, _netStream;
    private byte[]? _netLatest;
    private NetworkMode NetKind => (NetworkMode)NetMode.SelectedIndex;

    private void OpenNetwork(object sender, RoutedEventArgs args)
    {
        if (_closed || _exiting) return;
        if (_networkWindow is { } floating)
        {
            NavNetwork.IsChecked = false;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && !_exiting && _networkWindow == floating) RestoreWindow(floating);
            });
            return;
        }
        HideWorkspaces();
        NavNetwork.IsChecked = true;
        NetLayout.Visibility = Visibility.Visible;
        Heading.Text = "网络调试";
        SyncRail();
        InitializeNetwork();
    }

    private void InitializeNetwork()
    {
        if (NetMode.ItemsSource == null)
        {
            NetMode.ItemsSource = new[] { "TCP 客户端", "TCP 服务端", "UDP", "MQTT" };
            NetFormat.ItemsSource = new[] { "UTF-8", "GBK", "HEX" };
            NetEnding.ItemsSource = new[] { "无附加", "CRLF", "LF", "CR" };
            NetEnding.SelectedIndex = NetFormat.SelectedIndex = NetMode.SelectedIndex = 0;
            NetMode.SelectionChanged += (_, _) =>
            {
                if (NetKind == NetworkMode.Mqtt && NetPort.Text == "8080") NetPort.Text = NetTls.IsChecked == true ? "8883" : "1883";
                if (NetKind != NetworkMode.Mqtt && NetPort.Text is "1883" or "8883") NetPort.Text = "8080";
                UpdateNetworkOptions();
                _netDirty = true;
            };
            NetTls.Checked += (_, _) => { if (NetPort.Text == "1883") NetPort.Text = "8883"; };
            NetTls.Unchecked += (_, _) => { if (NetPort.Text == "8883") NetPort.Text = "1883"; };
            InitializeMqttLog();
            NetFormat.SelectionChanged += (_, _) =>
            {
                if (ShowingMqtt) RefreshMqtt(false);
                _netDirty = true;
            };
            NetFreeze.Unchecked += (_, _) => _netDirty = true;
            NetLog.SelectionChanged += (_, _) => { if (NetLog.SelectionLength > 0) NetFreeze.IsChecked = true; };
            UpdateNetworkOptions();
        }
        _netDirty = true;
    }

    private void NetworkResized(object sender, SizeChangedEventArgs args)
    {
        // The network controls may belong to a smaller, independent window.
        NetInput.MaxHeight = args.NewSize.Height < 480 ? 66 : 86;
        MqttSearch.PlaceholderText = args.NewSize.Width < 570 ? "搜索" : "搜索主题或正文";
    }

    private void UpdateNetworkOptions()
    {
        bool idle = _netCancel == null;
        NetMode.IsEnabled = NetHost.IsEnabled = NetPort.IsEnabled = NetBind.IsEnabled = NetBindPort.IsEnabled = idle;
        NetUser.IsEnabled = NetPassword.IsEnabled = NetTls.IsEnabled = NetSub.IsEnabled = NetClientId.IsEnabled = idle;
        NetRemote.Visibility = NetKind == NetworkMode.Server ? Visibility.Collapsed : Visibility.Visible;
        bool udp = NetKind == NetworkMode.Udp;
        NetLocal.Visibility = NetKind == NetworkMode.Server || udp ? Visibility.Visible : Visibility.Collapsed;
        NetLocalLabel.Visibility = udp ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(NetLocal, udp ? 1 : 0);
        Grid.SetColumn(NetLocal, udp ? 0 : 1);
        Grid.SetColumnSpan(NetLocal, udp ? 2 : 1);
        NetLocal.Margin = new Thickness(0, udp ? 8 : 0, 0, 0);
        NetPeer.Visibility = NetKind == NetworkMode.Server ? Visibility.Visible : Visibility.Collapsed;
        NetBroker.Visibility = NetPublication.Visibility = NetKind == NetworkMode.Mqtt ? Visibility.Visible : Visibility.Collapsed;
        NetworkDot.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        SetConnectionStyle(NetToggle, !idle);
        NetToggle.Content = !idle ? "断开" : NetKind is NetworkMode.Server or NetworkMode.Udp ? "开始监听" : "连接";
        bool ready = !idle && _network?.Ready.IsCompletedSuccessfully == true;
        NetSend.IsEnabled = ready;
        NetArt.Template = (ControlTemplate)Application.Current.Resources[ready ? "FlowArt" : "NetworkArt"];
        NetEmptyHint.Text = idle ? $"配置网络参数后，点击「{NetToggle.Content}」" : ready ? "等待收发数据" : "正在建立连接…";
        SetNetworkLogLayout();
    }

    private async void ToggleNetwork(object sender, RoutedEventArgs args)
    {
        if (_exiting || _closed) return;
        if (_netCancel != null) { _netCancel.Cancel(); return; }
        NetToggle.IsEnabled = false;
        try
        {
            var mode = NetKind;
            static int Port(string text, string label, int min) => int.TryParse(text, out int port) && port >= min && port <= 65535
                ? port : throw new ArgumentException($"{label}应为 {min} 到 65535。");
            int remote = mode == NetworkMode.Server ? 0 : Port(NetPort.Text, "目标端口", 1);
            int local = mode is NetworkMode.Server or NetworkMode.Udp ? Port(NetBindPort.Text, "本机端口", 0) : 0;
            if (mode is NetworkMode.Server or NetworkMode.Udp)
            {
                if (!IPAddress.TryParse(NetBind.Text.Trim(), out var bind)) throw new ArgumentException("请填写有效的本机 IP。");
                if (!IPAddress.IsLoopback(bind) &&
                    !await ConfirmNetwork("允许其他设备访问？", $"将在 {bind} 的端口 {local} 接收外部数据，请确认网络和监听地址。", "开始监听")) return;
            }
            if (mode == NetworkMode.Mqtt && NetTls.IsChecked != true && NetPassword.Password.Length > 0 &&
                !await ConfirmNetwork("未启用 TLS", "用户名与密码将以明文传输。请确认仅在可信网络调试。", "继续连接")) return;
            if (_closed || _exiting) return;
            string subscription = mode == NetworkMode.Mqtt ? string.Join("\n", MqttSubscriptions.Parse(SubscriptionText)) : "";
            var options = new NetworkOptions(mode, NetHost.Text.Trim(), remote, NetBind.Text.Trim(), local, subscription,
                NetUser.Text, mode == NetworkMode.Mqtt ? NetPassword.Password : "", NetTls.IsChecked == true, NetClientId.Text.Trim());
            if (mode == NetworkMode.Mqtt) NetPassword.Password = "";
            _netLifetime = RunNetwork(options);
        }
        catch (Exception ex) { if (!_closed) NotifyNetwork(ex.Message); }
        finally { if (!_closed) NetToggle.IsEnabled = true; }
    }

    private async Task RunNetwork(NetworkOptions options)
    {
        using var cancel = new CancellationTokenSource();
        _netCancel = cancel;
        var session = _network = new NetworkSession(options, cancel.Token, _benchRecorder);
        ClearNetwork(this, new());
        NetPeer.ItemsSource = null;
        _netStream = options.Mode is NetworkMode.Client or NetworkMode.Server;
        NetStatus.Text = "正在建立连接…";
        UpdateNetworkOptions();
        try
        {
            await session.Ready;
            NetStatus.Text = options.Mode switch
            {
                NetworkMode.Server => $"正在监听    {session.Local}",
                NetworkMode.Udp => $"本机    {session.Local}",
                NetworkMode.Mqtt => options.Tls ? "MQTT 3.1.1   ·   TLS   ·   QoS 0" : "MQTT 3.1.1   ·   QoS 0",
                _ => $"已连接    {session.Local}"
            };
            UpdateNetworkOptions();
            await session.Completion;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) { if (!_exiting) NotifyNetwork("网络连接失败。" + ex.Message); }
        finally
        {
            await session.Completion;
            DrainNetwork(session);
            _network = null;
            _netCancel = null;
            NetStatus.Text = "已断开";
            NetPeer.ItemsSource = null;
            UpdateNetworkOptions();
        }
    }

    private async void SendNetwork(object sender, RoutedEventArgs args)
    {
        if (_closed || _exiting || _network is not { } network) return;
        NetSend.IsEnabled = false;
        try
        {
            var packet = Packet.Create(NetInput.Text, NetFormat.SelectedIndex == 2 ? WireFormat.Hex : WireFormat.Text,
                (LineEnding)NetEnding.SelectedIndex, NetFormat.SelectedIndex == 1 ? Charset.Gbk : Charset.Utf8);
            if (packet.Error != null) throw new ArgumentException(packet.Error);
            if (NetKind == NetworkMode.Server && NetPeer.SelectedIndex < 0) throw new ArgumentException("请选择在线客户端或全部客户端。");
            string target = NetKind == NetworkMode.Mqtt ? NetPub.Text.Trim() : NetPeer.SelectedIndex > 0 ? (string)NetPeer.SelectedItem : "";
            await network.To(target).SendAsync(packet.Bytes);
        }
        catch (Exception ex) { if (!_closed && !_exiting && _network == network) NotifyNetwork("网络发送失败。" + ex.Message); }
        finally { if (!_closed && _network == network) NetSend.IsEnabled = true; }
    }

    private void DrainNetwork(NetworkSession session)
    {
        var events = session.Drain();
        foreach (var e in events)
        {
            _networkLog.Enqueue(e);
            _netBytes += e.Bytes.Length + e.Endpoint.Length;
            while (_networkLog.Count > 500 || _networkLog.Count > 1 && _netBytes > 256 * 1024)
            {
                var old = _networkLog.Dequeue();
                _netBytes -= old.Bytes.Length + old.Endpoint.Length;
            }
        }
        if (events.Length > 0)
        {
            _netDirty = true;
            if (ShowingMqtt && MqttPaused)
            {
                _mqttPending += events.Length;
                UpdateMqttFooter();
            }
        }
        NetCounts.Text = $"RX {session.Received:N0} B    TX {session.Sent:N0} B    ·    最近 {_networkLog.Count} 条" +
            (session.Skipped > 0 ? $"    ·    队列丢弃 {session.Skipped}" : "");
        if (_networkWindow != null) _networkWindow.Totals = NetCounts.Text;
        if (NetKind != NetworkMode.Server) return;
        string[] peers = ["全部客户端", .. session.Peers];
        if (NetPeer.ItemsSource is string[] oldPeers && oldPeers.SequenceEqual(peers)) return;
        var selected = NetPeer.SelectedItem as string;
        NetPeer.ItemsSource = peers;
        NetPeer.SelectedIndex = selected != null ? Array.IndexOf(peers, selected) : peers.Length == 2 ? 1 : -1;
    }

    private void NetworkTick()
    {
        if ((_network == null && !_netDirty) || Environment.TickCount64 < _netAt) return;
        _netAt = Environment.TickCount64 + 160;
        if (_network != null) DrainNetwork(_network);
        if (!_netDirty || (_networkWindow == null && NetLayout.Visibility != Visibility.Visible)) return;
        if (ShowingMqtt)
        {
            if (!MqttPaused)
            {
                _netDirty = false;
                RefreshMqtt(true);
            }
            return;
        }
        if (NetFreeze.IsChecked == true) return;
        _netDirty = false;
        string preview = NetworkPreview.Render(_networkLog, _netStream, NetFormat.SelectedIndex == 2 ? WireFormat.Hex : WireFormat.Text,
            NetFormat.SelectedIndex == 1 ? Charset.Gbk : Charset.Utf8);
        NetLog.Text = preview;
        NetEmpty.Visibility = ShowFlash(preview.Length == 0);
        _netLatest = _networkLog.LastOrDefault(e => e.Direction == Direction.RX)?.Bytes;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && NetFreeze.IsChecked != true && FindScroll(NetLog) is { } viewer)
            {
                viewer.UpdateLayout();
                viewer.ChangeView(null, viewer.ScrollableHeight, null, true);
            }
        });
    }

    private void ClearNetwork(object sender, RoutedEventArgs args)
    {
        _network?.Drain();
        _networkLog.Clear();
        _netBytes = 0;
        _netLatest = null;
        NetFreeze.IsChecked = false;
        NetLog.Text = "";
        ClearMqttLog();
        NetEmpty.Visibility = Visibility.Visible;
        _netDirty = true;
    }

    private void CopyNetwork(object sender, RoutedEventArgs args)
    {
        if (ShowingMqtt)
        {
            CopyMqttView();
            return;
        }
        string text = NetLog.SelectionLength > 0 ? NetLog.SelectedText : NetLog.Text;
        if (text.Length > 0) CopyValue(text);
    }

    private void TransferPacket(object sender, RoutedEventArgs args) =>
        TransferNetworkData(_mqttSelected?.Entry.Bytes ?? _netLatest);

    private void TransferNetworkData(byte[]? data)
    {
        if (data == null || data.Length == 0) { NotifyNetwork("尚未收到数据。"); return; }
        if (data.Length > Packet.MaxLength) { NotifyNetwork("单次解析最多 64 KiB。"); return; }
        if (_wireRun != null || !_wireDrain.IsCompleted) { NotifyNetwork("请先停止协议解析中的串口监听。"); return; }
        if (_extracting != null) { NotifyNetwork("请等待智能提取完成。"); return; }
        OpenWire(this, new());
        ReturnWireInput(this, new());
        WireInput.Text = Packet.FormatHex(data);
        if (_networkWindow != null) DispatcherQueue.TryEnqueue(() => { if (!_closed && !_exiting) RestoreWindow(this); });
    }
}
