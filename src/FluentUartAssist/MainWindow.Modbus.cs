using System.Diagnostics;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed class GroupState(PollGroup group)
    {
        public PollGroup Group = group;
        public readonly Guid Id = Guid.NewGuid();
        public BusStatistics Stats = new();
        public byte[]? Bytes;
        public string State = "";
        public long Good, Bad;
        public DateTime? LastGood;
        public bool Failed;
        public long Elapsed;
        public long? ActualPeriod;
        public PollMonitor Monitor = new();
    }

    private readonly List<GroupState> _groups = [new(PollGroup.Demo())];
    private GroupState SelectedGroup => _groups[Math.Max(0, BusGroup.SelectedIndex)];
    private CancellationTokenSource? _busCancel;
    private Task _busTask = Task.CompletedTask;
    private DemoModbusClient _demoBus = new();
    private bool _busSerial, _busReady;
    private PollSchedule? _schedule;
    private ModbusMode BusMode => BusSource.SelectedIndex switch { 2 => ModbusMode.Ascii, 3 => ModbusMode.Tcp, _ => ModbusMode.Rtu };

    private void InitializeBus()
    {
        InitializeDiagnostics();
        BusSource.ItemsSource = new[] { "模拟设备", "RTU · 串口", "ASCII · 串口", "TCP · 网络" };
        BusSource.SelectedIndex = 0;
        BusSource.SelectionChanged += (_, _) =>
        {
            ResetBusData();
            UpdateHeader();
            RenderBus();
            UpdateBus();
        };
        BusGroup.SelectionChanged += (_, _) => { if (_busReady && BusGroup.SelectedIndex >= 0) RenderBus(); };
        if (File.Exists(TemplatePath))
        {
            try { ApplyTemplate(DeviceTemplate.Load(TemplatePath)); }
            catch (Exception ex) { Notify("读取设备模板失败，已载入示例。" + ex.Message); }
        }
        SelectGroup(0);
        TraceField.SelectionChanged += (_, _) => DrawTrace();
        _busReady = true;
        RenderBus();
    }

    private void SelectGroup(int index)
    {
        BusGroup.ItemsSource = _groups.Select(g => g.Group.Name + (g.Group.Enabled ? "" : " · 已停用")).ToArray();
        BusGroup.SelectedIndex = index;
    }

    private void OpenBus(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(BusLayout)) { NavBus.IsChecked = false; return; }
        HideWorkspaces();
        NavBus.IsChecked = true;
        BusLayout.Visibility = Visibility.Visible;
        Heading.Text = "Modbus";
        SyncRail();
        UpdateBus();
        RenderBus();
    }

    private static void ClearData(GroupState g)
    {
        g.Bytes = null;
        g.State = "";
        g.Good = g.Bad = g.Elapsed = 0;
        g.LastGood = null;
        g.ActualPeriod = null;
        g.Failed = false;
        g.Monitor = new();
    }

    private void UpdateBus()
    {
        if (!_busReady) return;
        bool busy = _busCancel != null;
        BusEdit.IsEnabled = !busy;
        if (BusViews.SelectedItem == FieldTab) RenderFields(SelectedGroup);
        if (BusViews.SelectedItem == RawTab) UpdateRawHint();
        NewGroup.IsEnabled = !busy && _groups.Count < 32;
        BusSource.IsEnabled = !busy && _tcp == null;
        TcpHost.IsEnabled = TcpPort.IsEnabled = !busy && _tcp == null;
        SetConnectionStyle(TcpConnect, _tcp != null);
        TcpConnect.Content = _tcp != null ? "断开 TCP" : "连接 TCP";
        TcpConnect.IsEnabled = !busy;
        ReconnectTcp.IsEnabled = !busy;
        BusRead.IsEnabled = !busy || _schedule != null;
        BusRead.Content = _schedule == null ? "读取一次" : "优先读取";
        GroupPause.Visibility = _schedule == null ? Visibility.Collapsed : Visibility.Visible;
        BusPoll.Content = busy ? "停止" : "开始轮询";
        BusDot.Visibility = busy || _slave != null || _csv != null ? Visibility.Visible : Visibility.Collapsed;
        BusActivity.Text = (busy ? "任务进行中" : "就绪") + (_csv != null ? "   ·   CSV 记录中" : "");
        UpdateSlaveControls();
        UpdateTotals();
    }

    private void BusViewChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs e)
    {
        if (_busReady) RenderBus();
    }

    // Update only changed rows so polling does not move the scroll position.
    private static void RefreshRows<T>(ListView view, T[] values)
    {
        if (view.ItemsSource is not System.Collections.ObjectModel.ObservableCollection<T> rows || rows.Count != values.Length)
        {
            view.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<T>(values);
            return;
        }
        for (int i = 0; i < values.Length; i++)
            if (!EqualityComparer<T>.Default.Equals(rows[i], values[i])) rows[i] = values[i];
    }

    private void GroupSummaryResized(object sender, SizeChangedEventArgs args)
    {
        if (_ready && args.NewSize.Width != args.PreviousSize.Width) UpdateGroupSummary();
    }

    private void UpdateGroupSummary()
    {
        if (_groups.Count == 0 || BusGroup.SelectedIndex >= _groups.Count) return;
        var g = SelectedGroup;
        string separator = GroupSummary.ActualWidth < 250 ? "\n" : " · ";
        BusDescription.Text = g.Group.Description.Replace("   ·   ", " · ") + separator + PollStatus(g, _groups.IndexOf(g));
    }

    private void RenderBus()
    {
        var g = SelectedGroup;
        int groupIndex = _groups.IndexOf(g);
        bool paused = _schedule?.Paused(groupIndex) ?? !g.Group.Enabled;
        GroupPause.Content = paused ? "启动该组" : "暂停该组";
        UpdateGroupSummary();
        BusState.Text = g.State.Length > 0 ? g.State : BusSource.SelectedIndex == 0
            ? "模拟设备  ·  不会连接实际设备，配置中可修改起始地址和周期。"
            : BusMode == ModbusMode.Tcp ? _tcp != null ? "已连接 TCP，等待读取。" : "请先连接 TCP 主机。"
            : _session != null && !_session.Options.IsLocal ? "串口已连接，等待读取。" : "请先连接串口。地址从 0 开始，支持十进制或 0x 前缀。";
        BusBytes.Text = "Payload  " + (g.Bytes == null ? "—" : Packet.FormatHex(g.Bytes));
        UpdateTotals();
        RenderFrames();
        RenderMonitor(g);
        RenderFields(g);
        RenderBoard();
        bool raw = BusViews.SelectedItem == RawTab;
        RawView.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
        BusEmpty.Visibility = raw && g.Bytes == null ? Visibility.Visible : Visibility.Collapsed;
        if (raw)
        {
            int previous = RawRows.SelectedIndex;
            RefreshRows<RegisterRow>(RawRows, g.Bytes == null ? [] : g.Group.Rows(g.Bytes).ToArray());
            if (RawRows.Items.Count > 0) RawRows.SelectedIndex = Math.Clamp(previous, 0, RawRows.Items.Count - 1);
            UpdateRawHint();
        }
    }

    private static TextBox InputBox(string header, object value, int limit = 10) =>
        new() { Header = header, Text = value.ToString(), MaxLength = limit, HorizontalAlignment = HorizontalAlignment.Stretch };

    private static Grid FormLine(params FrameworkElement[] cells)
    {
        var row = new Grid { ColumnSpacing = 10 };
        foreach (var cell in cells)
        {
            Grid.SetColumn(cell, row.Children.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(cell);
        }
        return row;
    }

    private void EditBusGroup(object sender, RoutedEventArgs args) => ConfigureGroup(false);

    private async void ConfigureGroup(bool add)
    {
        if (_busCancel != null) return;
        var original = add ? new PollGroup { Name = $"设备 {_groups.Count + 1}" } : SelectedGroup.Group;
        var enabled = new CheckBox { Content = "参与轮询", IsChecked = original.Enabled };
        var name = InputBox("组名", original.Name, 48);
        var function = OptionsBox("功能码", Functions.Take(4).Select(f => $"{f.Code:X2}  {f.Label}").ToArray(), original.Function - 1);
        var unit = InputBox("站号", original.Unit);
        var addressMode = OptionsBox("地址格式", ["零基", "一基", "PLC", "HEX"], (int)original.Addressing);
        var start = InputBox("起始地址", original.DisplayAddress(0));
        var conversion = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var area = original.Function;
        var mode = original.Addressing;
        void ConvertAddress()
        {
            if (function.SelectedIndex < 0 || addressMode.SelectedIndex < 0) return;
            var before = mode;
            var oldArea = area;
            mode = (AddressView)addressMode.SelectedIndex;
            area = (byte)(function.SelectedIndex + 1);
            try
            {
                int address = RegisterAddress.Parse(start.Text, oldArea, before);
                if (before != mode || oldArea != area) start.Text = RegisterAddress.Format(address, area, mode);
                conversion.Text = $"协议地址 {address}    ·    0x{address:X4}    ·    PLC {RegisterAddress.Format(address, area, AddressView.Plc)}";
            }
            catch (ArgumentException ex)
            {
                if (before != mode || oldArea != area) start.Text = "";
                conversion.Text = ex.Message;
            }
        }
        function.SelectionChanged += (_, _) => ConvertAddress();
        addressMode.SelectionChanged += (_, _) => ConvertAddress();
        start.TextChanged += (_, _) => ConvertAddress();
        ConvertAddress();
        var count = InputBox("数量", original.Count);
        var period = InputBox("轮询周期 (ms)", original.Period);
        var timeout = InputBox("响应超时 (ms)", original.Timeout);
        var gap = InputBox("请求后间隔 (ms)", original.Gap);
        var retries = InputBox("读取重试 (0–5)", original.Retries);
        var priority = OptionsBox("优先级", ["低","普通","高"], original.Priority);
        var failures = InputBox("失败几轮后退避 (0 关闭)", original.FailureLimit);
        var probe = InputBox("退避探测间隔 (ms)", original.ProbePeriod);
        var clear = new CheckBox { Content = "移除原有字段（缩小范围或切换位表时可选）" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Width = 410, Spacing = 10, Children =
            { name, FormLine(unit, function), FormLine(addressMode, start, count), conversion, FormLine(period, timeout), FormLine(gap, retries, priority), FormLine(failures, probe), enabled, clear, error } };
        if (original.Fields.Length == 0) clear.Visibility = Visibility.Collapsed;
        var dialog = Dialog(add ? "新增读取组" : "读取配置", new ScrollViewer { Content = form }, "保存");
        PollGroup? updated = null;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                updated = original with
                {
                    Enabled = enabled.IsChecked == true, Fields = clear.IsChecked == true ? [] : original.Fields,
                    Name = name.Text.Trim(), Unit = PollGroup.Parse(unit.Text, "站号"), Function = (byte)(function.SelectedIndex + 1),
                    Addressing = mode, Address = RegisterAddress.Parse(start.Text, area, mode), Count = PollGroup.Parse(count.Text, "数量"),
                    Gap = PollGroup.Parse(gap.Text, "间隔"), Retries = PollGroup.Parse(retries.Text, "重试次数"), Priority = priority.SelectedIndex,
                    FailureLimit = PollGroup.Parse(failures.Text, "失败阈值"), ProbePeriod = PollGroup.Parse(probe.Text, "探测间隔"),
                    Period = PollGroup.Parse(period.Text, "周期"), Timeout = PollGroup.Parse(timeout.Text, "超时")
                };
                if (_groups.Any(g => (add || g != SelectedGroup) && string.Equals(g.Group.Name, updated.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("读取组名称重复。");
                updated.Validate();
                updated.Read(BusMode).Build();
            }
            catch (ArgumentException ex) { e.Cancel = true; error.Text = ex.Message; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || updated == null || _closed) return;
        int index = add ? _groups.Count : BusGroup.SelectedIndex;
        if (add) _groups.Add(new(updated)); else _groups[index] = new(updated);
        SaveTemplate();
        if (updated.Fields.Length == 0) BusViews.SelectedItem = RawTab;
        SelectGroup(index);
        RenderBus();
    }

    private void BusMenu(object sender, RoutedEventArgs args)
    {
        var menu = new MenuFlyout();
        void Item(string title, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Item("写入线圈或寄存器…", WriteBus, _busCancel == null);
        Item("扩展功能与设备识别…", AdvancedBus, _busCancel == null);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("新增读取组…", () => ConfigureGroup(true), _busCancel == null && _groups.Count < 32);
        Item("删除当前组…", RemoveGroup, _busCancel == null && _groups.Count > 1);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("导入设备模板…", ImportTemplate, _busCancel == null && _tcp == null);
        Item("导出设备模板…", ExportTemplate);
        Item("载入多站示例…", LoadWorkbench, _busCancel == null && _tcp == null);
        Item("载入传感器示例…", RestoreDemo, _busCancel == null && _tcp == null);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("复制 Payload", () => CopyValue(Packet.FormatHex(SelectedGroup.Bytes!)), SelectedGroup.Bytes != null);
        Item("打开报文生成器", () => { OpenTerminal(sender, args); ShowTool(ToolPane.Modbus); });
        menu.ShowAt((FrameworkElement)sender);
    }

    private string PollStatus(GroupState g, int index)
    {
        if (_schedule == null) return g.Group.Enabled ? $"超时 {g.Group.Timeout} ms" : "未参与轮询";
        if (_schedule.Paused(index)) return "已暂停";
        if (_schedule.Offline(index)) return $"离线探测 · {Math.Max(g.Group.Period, g.Group.ProbePeriod)} ms";
        if (_schedule.Retry(index) > 0) return $"待重试 {_schedule.Retry(index)}/{g.Group.Retries}";
        return g.ActualPeriod is long period ? $"实际 {period} ms" : "轮询中";
    }

    private void PauseGroup(object sender, RoutedEventArgs args)
    {
        if (_schedule == null) return;
        int index = BusGroup.SelectedIndex;
        if (_schedule.Paused(index))
        {
            try { SelectedGroup.Group.Read(BusMode).Build(); }
            catch (ArgumentException ex) { Notify(ex.Message); return; }
        }
        _schedule.Pause(index, !_schedule.Paused(index));
        RenderBus();
    }

    private void ReadBusOnce(object sender, RoutedEventArgs args)
    {
        if (_schedule == null) { StartBus(false); return; }
        try { SelectedGroup.Group.Read(BusMode).Build(); }
        catch (ArgumentException ex) { Notify(ex.Message); return; }
        _schedule.Request(BusGroup.SelectedIndex);
        BusState.Text = "已排队，当前请求完成并满足请求间隔后优先读取。";
    }
    private void PollBus(object sender, RoutedEventArgs args)
    {
        if (_busCancel != null) _busCancel.Cancel(); else StartBus(true);
    }

    private async Task StopBus()
    {
        _busCancel?.Cancel();
        await _busTask;
    }

    private void StartBus(bool repeat, ModbusRequest? write = null)
    {
        if (_closed || _exiting || _busCancel != null || !_slaveDrain.IsCompleted && _linkedSlave) return;
        ModbusClient client = _demoBus;
        if (BusMode == ModbusMode.Tcp)
        {
            if (_tcp == null) { Notify("请先连接 TCP 主机。"); return; }
            client = _tcp;
        }
        else if (BusSource.SelectedIndex > 0)
        {
            if (!CanSend || _session == null || _session.Options.IsLocal || _answer != null)
            {
                Notify("请连接物理串口并先停止自动应答、定时或批量发送。测试可选择模拟设备。");
                return;
            }
            client = new SerialModbusClient(_session, _vm.Log);
            _busSerial = true;
        }
        Notice.IsOpen = false;
        _busCancel = new();
        UpdateSend();
        _busTime.Start();
        _busTask = RunBus(client, repeat, write, _busCancel.Token);
    }

    private async Task RunBus(ModbusClient client, bool repeat, ModbusRequest? write, CancellationToken token)
    {
        try
        {
            if (write != null)
            {
                await RunWrite(client, write, token);
                return;
            }
            foreach (var group in _groups) group.ActualPeriod = null;
            var targets = repeat ? _groups.ToArray() : [SelectedGroup];
            foreach (var group in targets.Where(g => !repeat || g.Group.Enabled)) group.Group.Read(BusMode).Build();
            var schedule = repeat ? PollSchedule.Create(targets.Select(g => g.Group)) : null;
            _schedule = schedule;
            UpdateBus();
            RenderBoard();
            var clock = Stopwatch.StartNew();
            do
            {
                var (index, delay) = schedule?.Next(clock.ElapsedMilliseconds) ?? (0, 0);
                if (delay > 0)
                {
                    // Recheck the queue after a short wait so pause and manual reads remain responsive.
                    await Task.Delay(Math.Min(delay, 75), token);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                var g = targets[index];
                var request = g.Group.Read(BusMode);
                var watch = Stopwatch.StartNew();
                g.ActualPeriod = schedule?.Begin(index, clock.ElapsedMilliseconds);
                Exception? failure = null;
                try
                {
                    g.Bytes = await client.ExecuteAsync(request, g.Group.Timeout, token);
                    g.Good++;
                    g.LastGood = DateTime.Now;
                    g.State = $"{DateTime.Now:HH:mm:ss.fff}   ·   {watch.ElapsedMilliseconds} ms   ·   成功 {g.Good}   ·   失败 {g.Bad}";
                    g.Monitor.Append(DateTime.Now, g.Group.Fields.Select(f => f.Decode(g.Bytes)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failure = ex;
                    g.Bad++;
                    g.State = $"失败 {g.Bad}  ·  {ex.Message}  ·  {(g.Bytes == null ? "无有效数据" : "保留上次数据")}";
                }
                schedule?.Complete(index, clock.ElapsedMilliseconds, failure);
                var error = failure?.Message;
                g.Elapsed = watch.ElapsedMilliseconds;
                g.Failed = error != null;
                LogFrame(g, request, client, g.Elapsed, failure);
                try { _csv?.Append(DateTime.Now, g.Group, error == null ? g.Bytes : null, error, BusEndpoint); }
                catch (Exception ex) { Notify(ex.Message); await CloseCsv(); }
                if (BusLayout.Visibility == Visibility.Visible && !SlaveSelected && !PointSelected)
                {
                    if (g == SelectedGroup) RenderBus();
                    else { RefreshAlarms(); UpdateTotals(); RenderFrames(); RenderBoard(g); }
                }
                if (!repeat) break;
                if (client.IsBroken)
                {
                    if (client != _tcp || ReconnectTcp.IsChecked != true) break;
                    client = await ReconnectPolling(token);
                }
                await Task.Yield();
            } while (!token.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) Notify(ex.Message); }
        finally
        {
            if (client.IsBroken && client == _tcp)
            {
                _tcp.Dispose();
                _tcp = null;
                _linkedSlave = false;
                if (!_exiting && !_closed && _slaveDrain.IsCompleted) Notify("TCP 已断开，请检查连接后手动重连。", InfoBarSeverity.Warning);
            }
            _busTime.Stop();
            _schedule = null;
            _busSerial = false;
            _busCancel?.Dispose();
            _busCancel = null;
            if (!_closed) { UpdateSend(); RenderBus(); }
        }
    }
}
