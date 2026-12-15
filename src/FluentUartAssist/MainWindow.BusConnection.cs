using System.Diagnostics;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private TcpModbusClient? _tcp;
    private readonly Queue<string> _frames = [];
    private long _requests, _errors, _timeouts;

    private void ResetBusData()
    {
        foreach (var group in _groups) ClearData(group);
        ResetFrames();
    }

    private void ToggleTcp(object sender, RoutedEventArgs args)
    {
        if (_busCancel != null || _closed || _exiting) return;
        if (_tcp != null)
        {
            _tcp.Dispose();
            _tcp = null;
            UpdateBus();
            foreach (var g in _groups) g.State = "TCP 已断开，显示上次读取结果。";
            RenderBus();
            return;
        }
        if (!int.TryParse(TcpPort.Text, out int port) || port is < 1 or > 65535)
        { Notify("TCP 端口范围为 1 至 65535。"); return; }
        _busCancel = new();
        UpdateBus();
        _busTask = ConnectNetwork(TcpHost.Text.Trim(), port, _busCancel.Token);
    }

    private async Task ConnectNetwork(string host, int port, CancellationToken token)
    {
        try
        {
            Notice.IsOpen = false;
            BusState.Text = "正在连接 TCP…";
            var client = await TcpModbusClient.ConnectAsync(host, port, token);
            if (token.IsCancellationRequested || _closed || _exiting) { client.Dispose(); return; }
            _tcp = client;
            ResetBusData();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) Notify("无法连接 TCP。" + ex.Message); }
        finally
        {
            _busCancel?.Dispose();
            _busCancel = null;
            if (!_closed) { RenderBus(); UpdateBus(); }
        }
    }

    private async Task<TcpModbusClient> ReconnectPolling(CancellationToken token)
    {
        int seconds = 1;
        foreach (var g in _groups) g.Failed = true;
        RenderBoard();
        while (true)
        {
            BusState.Text = $"TCP 断开，{seconds} 秒后重连。点击停止取消。";
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            try
            {
                var fresh = await TcpModbusClient.ConnectAsync(TcpHost.Text.Trim(), int.Parse(TcpPort.Text), token);
                if (token.IsCancellationRequested) { fresh.Dispose(); token.ThrowIfCancellationRequested(); }
                _tcp?.Dispose();
                _tcp = fresh;
                return fresh;
            }
            catch (Exception ex) when (ex is TimeoutException or System.Net.Sockets.SocketException or IOException)
            {
                seconds = Math.Min(30, seconds * 2);
            }
        }
    }

    private void LogFrame(PollGroup group, ModbusClient client, long ms, string? failure)
    {
        _requests++;
        if (failure != null) _errors++;
        if (failure?.Contains("超时") == true) _timeouts++;
        if (_frames.Count == 100) _frames.Dequeue();
        _frames.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {BusSource.SelectedItem}  ·  {group.Name}  ·  {ms} ms  {failure}\n" +
            $"TX  {Packet.FormatHex(client.LastTx)}\nRX  {(client.LastRx.Length > 0 ? Packet.FormatHex(client.LastRx) : "—")}");
    }

    private string BusEndpoint => BusSource.SelectedIndex switch
        {
            0 => "模拟设备 · 本地内存",
            3 => _tcp == null ? "TCP 未连接" : $"TCP  {TcpHost.Text}:{TcpPort.Text}",
            _ => $"{BusSource.SelectedItem}  {_session?.Options.PortName ?? "未连接"}"
        };
    private void UpdateTotals()
    {
        BusTotals.Text = $"{BusEndpoint}    ·    {_groups.Count} 组    ·    请求 {_requests}    ·    失败 {_errors}    ·    超时 {_timeouts}";
    }

    private void RenderFrames()
    {
        FrameView.Visibility = BusViews.SelectedItem == FrameTab ? Visibility.Visible : Visibility.Collapsed;
        if (FrameView.Visibility != Visibility.Visible) return;
        FrameStats.Text = $"共 {_requests} 次   ·   成功 {_requests - _errors}   ·   失败 {_errors}   ·   超时 {_timeouts}";
        FrameText.Text = _frames.Count == 0 ? "等待通信，显示最近 100 次请求和响应。" : string.Join("\n\n", _frames.Reverse());
    }

    private void CopyFrames(object sender, RoutedEventArgs args) => CopyValue(FrameText.Text);
    private void ClearFrames(object sender, RoutedEventArgs args) { ResetFrames(); UpdateTotals(); RenderFrames(); }
    private void ResetFrames()
    {
        _frames.Clear();
        _requests = _errors = _timeouts = 0;
    }

    private void WriteBus() => EditWrite(-1);

    private async void EditWrite(int row)
    {
        if (_busCancel != null || _closed || _exiting) return;
        var serial = _session;
        var tcp = _tcp;
        bool demo = BusSource.SelectedIndex == 0;
        if (!demo && (BusMode == ModbusMode.Tcp ? tcp == null : !CanSend || _answer != null || serial!.Options.IsLocal))
        {
            Notify("请先连接设备并停止其他发送任务。");
            return;
        }
        var group = SelectedGroup.Group;
        var fn = OptionsBox("功能码", Functions.Skip(4).Select(f => $"{f.Code:X2}  {f.Label}").ToArray(), group.Bits ? 0 : 1);
        var unit = InputBox("站号", group.Unit);
        var address = InputBox("协议地址（零基）", group.Address + Math.Max(0, row));
        if (row >= 0) fn.IsEnabled = unit.IsEnabled = address.IsEnabled = false;
        var values = InputBox("线圈填 0 或 1，寄存器填十进制或 0x 值", "", 8192);
        values.PlaceholderText = "多个值用空格或逗号分隔";
        if (row >= 0 && SelectedGroup.Bytes is byte[] data)
        {
            var current = group.Rows(data).ElementAt(row);
            values.Header = $"地址 {group.DisplayAddress(row)} · 上次值 {current.Value}";
            values.PlaceholderText = group.Bits ? "新值 0 或 1" : "新值（十进制或 0x）";
        }
        values.AcceptsReturn = true;
        values.TextWrapping = TextWrapping.Wrap;
        values.MaxHeight = 130;
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var editor = Dialog("写入线圈或寄存器", new StackPanel { Spacing = 10, Width = 410,
            Children = { fn, FormLine(unit, address), values, error } }, "预览");
        ModbusRequest? cmd = null;
        editor.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                cmd = new(BusMode, Functions[4 + fn.SelectedIndex].Code, unit.Text, address.Text, values.Text.Trim());
                cmd.Build();
                if (PollGroup.Parse(cmd.Unit, "站号") == 0 && BusMode != ModbusMode.Tcp)
                    throw new ArgumentException("主站模式不允许广播写入。");
            }
            catch (ArgumentException ex) { e.Cancel = true; error.Text = ex.Message; }
        };
        if (await editor.ShowAsync() != ContentDialogResult.Primary || cmd == null || _closed) return;
        if (!demo && (cmd.Mode == ModbusMode.Tcp ? tcp != _tcp : serial != _session))
        { Notify("连接已改变，已取消写入。"); return; }
        await ConfirmWrite(cmd, fn.SelectedItem?.ToString() ?? "");
    }

    private async Task ConfirmWrite(ModbusRequest cmd, string label)
    {
        if (_busCancel != null || _closed || _exiting) return;
        var serial = _session;
        var tcp = _tcp;
        bool demo = BusSource.SelectedIndex == 0;
        if (!demo && (cmd.Mode == ModbusMode.Tcp ? tcp == null : !CanSend || _answer != null || serial == null || serial.Options.IsLocal))
        { Notify("请先连接设备并停止其他发送任务。"); return; }
        string target = demo ? "模拟设备（仅内存）" : BusMode == ModbusMode.Tcp ? $"{TcpHost.Text}:{TcpPort.Text}" : serial!.Options.PortName;
        var confirm = Dialog("确认写入", new ScrollViewer { Content = new TextBlock
        {
            Width = 410, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = $"{target}   ·   {label}\n站号 {cmd.Unit}   ·   零基地址 {cmd.Address}   ·   FC {cmd.Function:X2}\n写入值  {cmd.Argument}\n\n{cmd.Mode} 报文{(cmd.Mode == ModbusMode.Tcp ? "（事务号示例）" : "")}\n{Packet.FormatHex(cmd.Build())}\n\n请核对设备和数值。此操作仅发送一次。"
        } }, "确认写入");
        confirm.DefaultButton = ContentDialogButton.Close;
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closed) return;
        if (!demo && (cmd.Mode == ModbusMode.Tcp ? tcp != _tcp : serial != _session))
        { Notify("连接已改变，已取消写入。"); return; }
        if (demo == (BusSource.SelectedIndex == 0) && BusMode == cmd.Mode) StartBus(false, cmd);
    }

    private async Task RunWrite(ModbusClient client, ModbusRequest cmd, CancellationToken token)
    {
        var g = SelectedGroup;
        string? failure = null;
        var watch = Stopwatch.StartNew();
        try
        {
            await client.ExecuteAsync(cmd, g.Group.Timeout, token);
            g.State = $"{DateTime.Now:HH:mm:ss}   ·   收到写入确认，请重新读取以核对实际值。";
        }
        catch (Exception ex)
        {
            failure = ex is OperationCanceledException ? "写入等待已取消" : ex.Message;
            g.State = $"{failure}  ·  未确认写入，请先读取核对。";
        }
        LogFrame(g.Group, client, watch.ElapsedMilliseconds, failure);
        if (!_closed) RenderBus();
    }
}
