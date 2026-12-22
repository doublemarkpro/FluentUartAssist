using FluentUartAssist.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class BluetoothPanel : UserControl
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private readonly TrafficLog _log = new(50_000, 16 * 1024 * 1024);
    private readonly Dictionary<string, bool> _subscriptions = [];
    private readonly HashSet<ushort> _expanded = [];
    private BleProfile _profile = new();
    private BlePeer? _peer;
    private BleLink? _link;
    private BleChannel[] _writers = [];
    private bool _loading, _closing, _narrow, _sending;
    private ContentDialog? _dialog;
    private CancellationTokenSource? _job;
    private Task _work = Task.CompletedTask;
    private BleChannel? Destination => _writers.ElementAtOrDefault(Target.SelectedIndex);
    private bool Online => _link != null;
    internal Func<ulong, bool> IsClaimed { get; set; } = _ => false;
    internal Func<nint> WindowHandle { get; set; } = () => 0;
    internal Func<bool, List<CommandSpec>> Library { get; set; } = _ => [];
    internal Func<CommandSpec, Task>? SaveCommand { get; set; }
    internal Action<CommandSpec>? Remember { get; set; }
    internal Action? StateChanged { get; set; }
    internal ulong? ActiveAddress => Online || _job != null ? _peer?.Address : null;
    internal string? DeviceName => Online ? _peer?.Label : null;
    internal bool Busy => _job != null || _dialog != null || _exporting;
    internal bool RequiresWait => _dialog != null || _exporting;
    internal bool Exporting => _exporting;
    internal bool HasContent => Busy || Online || _log.State.Count > 0 || Draft.Text.Length > 0;
    internal string Summary => _peer == null ? "Bluetooth LE  ·  GATT 客户端" :
        $"{_peer.Label}  ·  {_peer.Mac}  ·  {(Online ? "已连接" : "未连接")}  ·  RX {_log.State.Rx:N0} B    TX {_log.State.Tx:N0} B";

    public BluetoothPanel()
    {
        InitializeComponent();
        MainWindow.SetConnectionStyle(Disconnect, true);
        LogHeading.SizeChanged += (_, args) => SendHeading.MinWidth = args.NewSize.Width;
        Ending.ItemsSource = new[] { "无行尾", "CRLF", "LF", "CR" };
        ApplyProfile();
        Target.SelectionChanged += (_, _) =>
        {
            if (_loading || Destination is not { } selected) return;
            SelectTarget(selected);
        };
        WriteMode.SelectionChanged += (_, _) =>
        {
            if (_loading || Destination is not { } selected) return;
            _profile = _profile with { NoResponse = selected.WithoutResponse(WriteMode.SelectedIndex == 1) };
            Persist();
        };
        RxMode.SelectionChanged += (_, _) => ChangeOptions(true);
        TxMode.SelectionChanged += (_, _) => ChangeFormat();
        Ending.SelectionChanged += (_, _) => ChangeOptions(false);
        Repeat.Click += (_, _) => UpdateControls();
        Draft.TextChanged += (_, _) => ValidateDraft();
        ActualThemeChanged += (_, _) => UpdateColors();
        UpdateColors();
        UpdateControls();
        Message("连接设备后，选择可写特征并订阅需要接收的通道。");
    }

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void Message(string text)
    {
        Status.Text = text;
        ToolTipService.SetToolTip(Status, text);
    }

    private void Resized(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        _narrow = width < 730;
        TitleLabel.Visibility = Show(width >= 540);
        Signal.Visibility = Show(width >= 650);
        Inspector.Width = _narrow ? double.NaN : width >= 880 ? 288 : 252;
        Grid.SetColumn(Inspector, _narrow ? 0 : 1);
        ShowServices.Visibility = Show(_narrow);
        LogHeading.Visibility = SendHeading.Visibility = WriteLabel.Visibility = Show(width >= 450);
        ShowServicesClicked(this, new());
    }

    private void ShowServicesClicked(object sender, RoutedEventArgs args)
    {
        bool tree = _narrow && ShowServices.IsChecked == true;
        Terminal.Visibility = Show(!tree);
        Inspector.Visibility = Show(!_narrow || tree);
        ShowServices.Content = tree ? "终端" : "服务";
    }

    private void UpdateControls()
    {
        bool idle = _job == null;
        Scan.IsEnabled = idle;
        Disconnect.Visibility = Show(Online);
        Reconnect.Visibility = Show(!Online);
        Reconnect.IsEnabled = _peer != null;
        Reconnect.Content = idle ? "重连" : "取消";
        Scan.Style = (Style)Application.Current.Resources[Online ? "DefaultButtonStyle" : "AccentButtonStyle"];
        PeerName.Text = _peer == null ? "未连接设备" : $"{_peer.Label}  ·  {(Online ? "已连接" : idle ? "未连接" : "连接中")}";
        ToolTipService.SetToolTip(PeerName, _peer?.Mac ?? "Bluetooth LE");
        Signal.Text = Online ? $"扫描 {_peer!.Rssi} dBm" : "";
        ServiceList.IsEnabled = idle;
        Refresh.IsEnabled = idle && Online;
        NoServices.Visibility = Show(!Online);
        EmptyArt.Template = (ControlTemplate)Application.Current.Resources[Online ? "FlowArt" : "BluetoothArt"];
        EmptyText.Text = Online ? "等待收发数据" : "扫描并连接 BLE 设备";
        Target.IsEnabled = idle && _writers.Length > 0;
        WriteMode.IsEnabled = idle && WriteMode.Items.Count > 1;
        Options.IsEnabled = Quick.IsEnabled = History.IsEnabled = Repeat.IsEnabled = TxMode.IsEnabled = Ending.IsEnabled = !_sending;
        UpdateEncodingMenus();
        Draft.IsReadOnly = _sending;
        SendLabel.Text = _sending ? "停止" : Repeat.IsChecked == true ? "开始定时" : "发送";
        ToolTipService.SetToolTip(Repeat, $"发送完成后等待 {_profile.RepeatMs} ms");
        ServiceCount.Text = Online ? $"{_link!.Services.Count} 项服务" : "";
        UpdateMtu();
        ValidateDraft();
        StateChanged?.Invoke();
    }

    private void UpdateMtu()
    {
        int mtu = _link?.Mtu ?? 0;
        string detail = mtu >= 23 ? $"MTU {mtu}  ·  每包 ≤ {BleWriter.PayloadLimit(mtu)} B" : "MTU 未知  ·  每包 ≤ 20 B";
        string label = Online ? $"已订阅 {_subscriptions.Count}  ·  {detail}" : "未连接";
        if (Subscribers.Text != label)
        {
            Subscribers.Text = label;
            ToolTipService.SetToolTip(Subscribers, label);
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, int timeoutSeconds = 15)
    {
        if (_closing || _job != null) return;
        using var cancel = _job = new CancellationTokenSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        if (timeoutSeconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        UpdateControls();
        try { await action(timeout.Token); }
        catch (OperationCanceledException)
        {
            Message(cancel.IsCancellationRequested ? "操作已停止，已写入的分包保留在日志中。" : "蓝牙操作超时，请检查设备和连接。");
        }
        catch (Exception ex) { Message("蓝牙操作失败。" + ex.Message); }
        finally
        {
            _job = null;
            _sending = false;
            if (!_closing) UpdateControls();
        }
    }

    private async void ConnectionClicked(object sender, RoutedEventArgs args)
    {
        if (_closing) return;
        if (ReferenceEquals(sender, Reconnect))
        {
            if (_job != null) _job.Cancel();
            else if (_peer != null) Connect(_peer);
            return;
        }
        if (_link is not { } link) return;
        // Stop a repeated or fragmented write before releasing its GATT objects.
        _job?.Cancel();
        await _work;
        if (!_closing && _link == link) CloseLink("已断开，日志已保留。");
    }

    private void RefreshClicked(object sender, RoutedEventArgs args)
    {
        if (_peer != null) Connect(_peer);
    }

    private void Connect(BlePeer peer)
    {
        if (_closing || _job != null) return;
        if (IsClaimed(peer.Address)) { Message("另一个会话正在使用此蓝牙设备，请先断开。"); return; }
        CloseLink("正在连接并发现 GATT 服务…");
        if (peer.Address != _peer?.Address || peer.Type != _peer.Type)
        {
            _expanded.Clear();
            ClearLog(this, new());
        }
        _peer = peer;
        _work = RunAsync(async token =>
        {
            var link = new BleLink(peer, _log);
            try
            {
                link.Disconnected += LostConnection;
                await link.DiscoverAsync(token);
                var saved = File.Exists(peer.ProfilePath) ? BleProfile.Load(peer.ProfilePath) :
                    _profile with { Target = null, Subscriptions = null, NoResponse = false };
                var draft = _profile;
                _profile = saved.Resolve(link.Channels);
                // Do not reinterpret a pending draft when changing the device.
                if (Draft.Text.Length > 0)
                    _profile = _profile with { Send = draft.Send, HexSend = draft.HexSend, Ending = draft.Ending };
                _link = link;
                _writers = link.Channels.Where(c => c.Writable).ToArray();
                ApplyProfile();
                var failures = new List<string>();
                foreach (var sub in _profile.Subscriptions!)
                {
                    token.ThrowIfCancellationRequested();
                    var channel = link.Channels.Single(c => c.Key == sub.Key);
                    try
                    {
                        await link.SubscribeAsync(channel, sub.Indicate, token);
                        _subscriptions.Add(channel.Key, sub.Indicate);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        failures.Add($"{BleChannel.ShortId(channel.Id)} 订阅失败，{ex.Message}");
                    }
                }
                token.ThrowIfCancellationRequested();
                if (!link.Connected) throw new IOException("设备已断开。");
                foreach (var svc in link.Services.Where(s => s.Channels.Any(c => c.Writable || c.Subscribable)))
                    _expanded.Add(svc.Handle);
                if (_expanded.Count == 0) _expanded.Add(link.Services.First().Handle);
                RenderTree();
                string tip = Destination == null ? _writers.Length == 0 ? "没有可写特征。" : "请选择写入特征。" : $"写入通道 {BleChannel.ShortId(Destination.Id)}。";
                if ((saved.Subscriptions?.Length ?? 0) > _profile.Subscriptions.Length) failures.Add("有已保存的订阅未匹配，请核对服务。");
                Message(failures.Count == 0 ? $"已发现 {link.Services.Count} 项服务、{link.Channels.Length} 个特征。{tip}" : string.Join("  ", failures));
            }
            catch
            {
                if (_link == link) CloseLink("");
                else { link.Disconnected -= LostConnection; link.Dispose(); }
                throw;
            }
        }, 45);
    }

    private void LostConnection(BleLink source) => _ui.TryEnqueue(async () =>
    {
        if (_closing || _link != source) return;
        _job?.Cancel();
        await _work;
        if (!_closing && _link == source) CloseLink("设备已断开，定时发送已停止。可点击「重连」或重新扫描。");
    });

    private void CloseLink(string message)
    {
        if (_link is { } link)
        {
            _link = null;
            link.Disconnected -= LostConnection;
            link.Dispose();
        }
        _subscriptions.Clear();
        _writers = [];
        _loading = true;
        Target.ItemsSource = WriteMode.ItemsSource = null;
        _loading = false;
        Services.Children.Clear();
        if (!_closing) { Message(message); UpdateControls(); }
    }

    internal async Task StopAsync()
    {
        _closing = true;
        _dialog?.Hide();
        _job?.Cancel();
        await _work;
        CloseLink("");
    }

    private void Persist()
    {
        if (!Online || _peer == null || _loading) return;
        try { LocalFiles.Save(_peer.ProfilePath, _profile); }
        catch (Exception ex) { Message("无法保存蓝牙配置。" + ex.Message); }
    }

    private void SelectTarget(BleChannel selected)
    {
        _profile = _profile with { Target = selected.Key, NoResponse = selected.WithoutResponse(_profile.NoResponse) };
        _loading = true;
        SetWriteMode();
        _loading = false;
        RenderTree();
        Message($"写入通道 {BleChannel.ShortId(selected.Id)}  ·  句柄 0x{selected.Handle:X4}");
        Persist();
        UpdateControls();
    }

    private void SetWriteMode()
    {
        var selected = Destination;
        string[] modes = selected == null ? [] : selected.Supports(BleAccess.Write) && selected.Supports(BleAccess.WriteNoResponse)
            ? ["有响应", "无响应"] : selected.Supports(BleAccess.Write) ? ["有响应"] : ["无响应"];
        WriteMode.ItemsSource = modes;
        WriteMode.SelectedIndex = selected == null ? -1 : _profile.NoResponse && modes.Length > 1 ? 1 : 0;
        ToolTipService.SetToolTip(Target, selected?.Key ?? "选择可写特征");
    }

    private static string ServiceTitle(Guid id) => BleChannel.ShortId(id) switch
    {
        "1800" => "通用访问", "1801" => "通用属性", "180A" => "设备信息", "180F" => "电池服务",
        "180D" => "心率服务", "181A" => "环境传感", "6E400001" => "UART 服务", _ => "服务"
    };

    private void RenderTree()
    {
        Services.Children.Clear();
        if (_link == null) return;
        foreach (var service in _link.Services.OrderByDescending(s => s.Channels.Any(c => c.Writable)))
        {
            var group = new StackPanel { Spacing = 2 };
            var name = new TextBlock { Text = $"{ServiceTitle(service.Id)}   {BleChannel.ShortId(service.Id)}", FontWeight = FontWeights.SemiBold, FontSize = 13 };
            var arrow = new FontIcon { FontSize = 12 };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { arrow, name } };
            var header = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Content = line, HorizontalContentAlignment = HorizontalAlignment.Left };
            ToolTipService.SetToolTip(header, $"{service.Id:D}  ·  0x{service.Handle:X4}");
            var body = new StackPanel { Margin = new Thickness(9, 2, 0, 4), Spacing = 4 };
            void Expand(bool open)
            {
                if (open) _expanded.Add(service.Handle); else _expanded.Remove(service.Handle);
                arrow.Glyph = open ? "\uE70D" : "\uE76C";
                body.Visibility = Show(open);
            }
            Expand(_expanded.Contains(service.Handle));
            header.Click += (_, _) => Expand(!_expanded.Contains(service.Handle));
            if (service.Channels.Length == 0)
                body.Children.Add(new TextBlock { Text = service.Error ?? "无特征", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            foreach (var channel in service.Channels) body.Children.Add(ChannelRow(channel));
            group.Children.Add(header);
            group.Children.Add(body);
            Services.Children.Add(group);
        }
    }

    private Grid ChannelRow(BleChannel channel)
    {
        bool chosen = Destination == channel;
        string id = BleChannel.ShortId(channel.Id);
        var row = new Grid
        {
            ColumnDefinitions = { new(), new() { Width = GridLength.Auto } },
            Padding = new Thickness(7, 6, 2, 6), CornerRadius = new CornerRadius(5)
        };
        if (chosen) row.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 36, 132, 245));
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        var identifier = new TextBlock { Text = id, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.SemiBold, IsTextSelectionEnabled = true };
        ToolTipService.SetToolTip(row, $"{channel.Id:D}  ·  0x{channel.Handle:X4}");
        info.Children.Add(identifier);
        string properties = channel.Access.ToString().Replace("WriteNoResponse", "Write NR").Replace(", ", " · ");
        info.Children.Add(new TextBlock { Text = properties, FontSize = 12, Opacity = .78, TextWrapping = TextWrapping.Wrap });
        row.Children.Add(info);
        var actions = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        void Add(string label, Action click, bool enabled = true)
        {
            var button = new Button { Content = label, FontSize = 12, Padding = new Thickness(7, 3, 7, 4),
                IsEnabled = enabled, HorizontalAlignment = HorizontalAlignment.Right };
            AutomationProperties.SetName(button, id + " " + label);
            button.Click += (_, _) => click();
            actions.Children.Add(button);
        }
        if (channel.Writable)
            Add(chosen ? "✓ 写入通道" : "设为写入", () => Target.SelectedIndex = Array.IndexOf(_writers, channel), !chosen);
        if (channel.Subscribable)
        {
            foreach (bool indicate in new[] { false, true })
            {
                if (!channel.Supports(indicate ? BleAccess.Indicate : BleAccess.Notify)) continue;
                bool active = _subscriptions.TryGetValue(channel.Key, out bool type) && type == indicate;
                var toggle = new ToggleSwitch { IsOn = active, MinWidth = 0, OffContent = null, OnContent = null,
                    HorizontalAlignment = HorizontalAlignment.Right };
                var label = indicate ? "Indicate" : "Notify";
                if (channel.Supports(BleAccess.Notify) && channel.Supports(BleAccess.Indicate))
                    actions.Children.Add(new TextBlock { Text = label, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right });
                ToolTipService.SetToolTip(toggle, (active ? "取消订阅 " : "订阅 ") + label);
                AutomationProperties.SetName(toggle, id + " 订阅 " + label);
                toggle.Toggled += (_, _) => ToggleSubscription(channel, toggle, indicate, active);
                actions.Children.Add(toggle);
            }
        }
        if (channel.Supports(BleAccess.Read))
            Add("读取", () => _work = RunAsync(async token =>
            {
                await _link!.ReadAsync(channel, token);
                Message($"已读取 {id}，请查看收发日志。");
            }));
        return row;
    }

    private void ToggleSubscription(BleChannel channel, ToggleSwitch toggle, bool indicate, bool active)
    {
        if (_link is not { } link || _job != null || active == toggle.IsOn) return;
        _work = RunAsync(async token =>
        {
            try
            {
                await link.SubscribeAsync(channel, active ? null : indicate, token);
                if (active) _subscriptions.Remove(channel.Key); else _subscriptions[channel.Key] = indicate;
                _profile = _profile with { Subscriptions = _subscriptions.Select(s => new BleSubscription(s.Key, s.Value)).ToArray() };
                Message($"{BleChannel.ShortId(channel.Id)} 已{(active ? "取消订阅" : "订阅")}。");
                Persist();
            }
            finally { RenderTree(); }
        });
    }
}
