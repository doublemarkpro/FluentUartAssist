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
        public byte[]? Bytes;
        public string State = "";
        public long Good, Bad;
    }

    private readonly List<GroupState> _groups = [new(PollGroup.Demo())];
    private GroupState SelectedGroup => _groups[Math.Max(0, BusGroup.SelectedIndex)];
    private CancellationTokenSource? _busCancel;
    private Task _busTask = Task.CompletedTask;
    private DemoModbusClient _demoBus = new();
    private bool _busSerial, _busReady;
    private ModbusMode BusMode => BusSource.SelectedIndex == 2 ? ModbusMode.Ascii : ModbusMode.Rtu;

    private void InitializeBus()
    {
        BusSource.ItemsSource = new[] { "模拟设备", "RTU · 串口", "ASCII · 串口" };
        BusSource.SelectedIndex = 0;
        BusSource.SelectionChanged += (_, _) =>
        {
            foreach (var group in _groups) ClearData(group);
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
        _busReady = true;
        RenderBus();
    }

    private void SelectGroup(int index)
    {
        BusGroup.ItemsSource = _groups.Select(g => g.Group.Name).ToArray();
        BusGroup.SelectedIndex = index;
    }

    private void OpenBus(object sender, RoutedEventArgs args)
    {
        OpenUpdates(sender, args);
        HideUpdates();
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
        g.Good = g.Bad = 0;
    }

    private void UpdateBus()
    {
        if (!_busReady) return;
        bool busy = _busCancel != null;
        BusSource.IsEnabled = BusEdit.IsEnabled = !busy;
        BusRead.IsEnabled = !busy;
        BusPoll.Content = busy ? "停止" : "开始轮询";
        BusDot.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BusViewChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs e)
    {
        if (_busReady) RenderBus();
    }

    private void RenderBus()
    {
        var g = SelectedGroup;
        BusDescription.Text = g.Group.Description;
        BusState.Text = g.State.Length > 0 ? g.State : BusSource.SelectedIndex == 0
            ? "模拟设备  ·  不会连接实际设备，配置中可修改起始地址和周期。"
            : "请先连接串口。地址从 0 开始，支持十进制或 0x 前缀。";
        BusBytes.Text = "Payload  " + (g.Bytes == null ? "—" : Packet.FormatHex(g.Bytes));
        RenderFields(g);
        bool raw = BusViews.SelectedItem == RawTab;
        RawView.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
        BusEmpty.Visibility = raw && g.Bytes == null ? Visibility.Visible : Visibility.Collapsed;
        if (raw)
        {
            int previous = RawRows.SelectedIndex;
            RawRows.ItemsSource = g.Bytes == null ? null : g.Group.Rows(g.Bytes).ToArray();
            if (previous >= 0 && previous < RawRows.Items.Count) RawRows.SelectedIndex = previous;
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

    private async void EditBusGroup(object sender, RoutedEventArgs args)
    {
        if (_busCancel != null) return;
        var original = SelectedGroup.Group;
        var name = InputBox("组名", original.Name, 48);
        var function = OptionsBox("功能码", Functions.Take(4).Select(f => $"{f.Code:X2}  {f.Label}").ToArray(), original.Function - 1);
        var unit = InputBox("站号", original.Unit);
        var start = InputBox("起始地址（从 0 开始）", original.Address);
        var count = InputBox("数量", original.Count);
        var period = InputBox("轮询周期 (ms)", original.Period);
        var timeout = InputBox("响应超时 (ms)", original.Timeout);
        var clear = new CheckBox { Content = "移除原有字段（缩小范围或切换位表时可选）" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Width = 410, Spacing = 10, Children =
            { name, FormLine(unit, function), FormLine(start, count), FormLine(period, timeout), clear, error } };
        var dialog = Dialog("读取配置", new ScrollViewer { Content = form }, "保存");
        PollGroup? updated = null;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                updated = original with
                {
                    Fields = clear.IsChecked == true ? [] : original.Fields,
                    Name = name.Text.Trim(), Unit = PollGroup.Parse(unit.Text, "站号"), Function = (byte)(function.SelectedIndex + 1),
                    Address = PollGroup.Parse(start.Text, "地址"), Count = PollGroup.Parse(count.Text, "数量"),
                    Period = PollGroup.Parse(period.Text, "周期"), Timeout = PollGroup.Parse(timeout.Text, "超时")
                };
                updated.Validate();
                updated.Read(BusMode).Build();
            }
            catch (ArgumentException ex) { e.Cancel = true; error.Text = ex.Message; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || updated == null || _closed) return;
        int index = BusGroup.SelectedIndex;
        _groups[index] = new(updated);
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
        Item("导入设备模板…", ImportTemplate, _busCancel == null);
        Item("导出设备模板…", ExportTemplate);
        Item("载入传感器示例…", RestoreDemo, _busCancel == null);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("复制 Payload", () => CopyValue(Packet.FormatHex(SelectedGroup.Bytes!)), SelectedGroup.Bytes != null);
        Item("打开报文生成器", () => { OpenTerminal(sender, args); ShowTool(ToolPane.Modbus); });
        menu.ShowAt((FrameworkElement)sender);
    }

    private void ReadBusOnce(object sender, RoutedEventArgs args) => StartBus(false);
    private void PollBus(object sender, RoutedEventArgs args)
    {
        if (_busCancel != null) _busCancel.Cancel(); else StartBus(true);
    }

    private async Task StopBus()
    {
        _busCancel?.Cancel();
        await _busTask;
    }

    private void StartBus(bool repeat)
    {
        if (_closed || _exiting || _busCancel != null) return;
        ModbusClient client = _demoBus;
        if (BusSource.SelectedIndex > 0)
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
        _busTask = RunBus(client, repeat, _busCancel.Token);
    }

    private async Task RunBus(ModbusClient client, bool repeat, CancellationToken token)
    {
        try
        {
            var g = SelectedGroup;
            var request = g.Group.Read(BusMode);
            request.Build();
            do
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    g.Bytes = await client.ExecuteAsync(request, g.Group.Timeout, token);
                    g.Good++;
                    g.State = $"{DateTime.Now:HH:mm:ss.fff}   ·   {watch.ElapsedMilliseconds} ms   ·   成功 {g.Good}   ·   失败 {g.Bad}";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    g.Bad++;
                    g.State = $"失败 {g.Bad}  ·  {ex.Message}  ·  { (g.Bytes == null ? "无有效数据" : "保留上次数据") }";
                }
                if (g == SelectedGroup && BusLayout.Visibility == Visibility.Visible) RenderBus();
                if (!repeat || client.IsBroken) break;
                await Task.Delay((int)Math.Max(1, g.Group.Period - watch.ElapsedMilliseconds), token);
            } while (!token.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) Notify(ex.Message); }
        finally
        {
            client.Dispose();
            _busSerial = false;
            _busCancel?.Dispose();
            _busCancel = null;
            if (!_closed) UpdateSend();
        }
    }
}
