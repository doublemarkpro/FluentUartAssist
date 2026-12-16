using System.Net;
using System.Net.Sockets;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private SlaveStations _bank = new(SlaveProfile.Example());
    private SlaveStation[] _units = [];
    private SlaveStation CurrentUnit => _units[Math.Max(0, SlaveUnits.SelectedIndex)];
    private string SlavePath => LocalFiles.PathFor($"modbus-slave-{_slot}.json");
    private SlaveHost? _slave, _lastSlave;
    private Task _slaveDrain = Task.CompletedTask;
    private bool _slaveSerial, _linkedSlave, _slaveReady;
    private bool SlaveSelected => _slaveReady && BusRole.SelectedItem == SlaveRole;
    private long _slaveRefresh, _motionChanges;
    private SlaveCounters? _previousSlave;
    private static readonly string[] AreaNames = ["线圈", "离散输入", "保持寄存器", "输入寄存器"];

    private void InitializeSlave()
    {
        SlaveProtocol.ItemsSource = new[] { "TCP · 网络", "RTU · 串口", "ASCII · 串口" };
        SlaveProtocol.SelectedIndex = 0;
        if (File.Exists(SlavePath))
        {
            try { _bank = new(SlaveProfile.Load(SlavePath)); }
            catch (Exception ex) { Notify("从站模板加载失败，已载入示例。" + ex.Message); }
        }
        LoadUnits(0);
        _slaveReady = true;
        BusRole.SelectionChanged += (_, _) => SwitchRole();
        SlaveProtocol.SelectionChanged += (_, _) => { UpdateHeader(); UpdateSlaveControls(); };
        SlaveUnits.SelectionChanged += (_, _) =>
        {
            if (SlaveUnits.SelectedIndex < 0) return;
            SelectArea();
            UpdateSlaveControls();
        };
        SlaveTabs.SelectionChanged += (_, _) => { SelectArea(); UpdateSlaveControls(); };
        SlaveFrames.IsItemClickEnabled = true;
        SlaveFrames.ItemClick += (_, _) => FreezeSlave.IsChecked = true;
        SelectArea();
        UpdateSlaveControls();
    }

    private void SwitchRole()
    {
        SlavePane.Visibility = SlaveSelected ? Visibility.Visible : Visibility.Collapsed;
        PointPane.Visibility = PointSelected ? Visibility.Visible : Visibility.Collapsed;
        if (PointSelected) ShowBooks();
        MasterPane.Visibility = SlaveSelected || PointSelected ? Visibility.Collapsed : Visibility.Visible;
        UpdateHeader();
        UpdateBus();
        if (SlaveSelected) RenderSlave(); else if (!PointSelected) RenderBus();
    }

    private void LoadUnits(int unit)
    {
        _units = _bank.Snapshot().Stations;
        SlaveUnits.ItemsSource = _units.Select(s => $"{s.Unit:D2}   {s.Name}" + (s.Online ? "" : " · 离线")).ToArray();
        SlaveUnits.SelectedIndex = Math.Max(0, Array.FindIndex(_units, s => s.Unit == unit));
    }

    private void SaveSlave()
    {
        try { _bank.Snapshot().Save(SlavePath); }
        catch (Exception ex) { if (!_closed) Notify("保存从站数据失败。" + ex.Message); }
    }

    private void UpdateSlaveControls()
    {
        if (!_slaveReady || SlaveUnits.SelectedIndex < 0) return;
        bool running = _slave != null, tcp = SlaveProtocol.SelectedIndex == 0;
        bool stopping = !_slaveDrain.IsCompleted;
        SlaveTcp.Visibility = SlaveLink.Visibility = tcp ? Visibility.Visible : Visibility.Collapsed;
        SlaveLink.Content = Root.ActualWidth is > 0 and < 730 ? "联调…" : "主站联调…";
        SlaveSerialHint.Visibility = tcp ? Visibility.Collapsed : Visibility.Visible;
        SlaveProtocol.IsEnabled = BindAddress.IsEnabled = BindPort.IsEnabled = !running && !stopping;
        UnitNew.IsEnabled = UnitEdit.IsEnabled = UnitRemove.IsEnabled = !running && !stopping;
        UnitRemove.IsEnabled &= _units.Length > 1;
        UnitNew.IsEnabled &= _units.Length < 247;
        SlaveOnline.IsChecked = CurrentUnit.Online;
        SlaveStart.Content = stopping ? "停止中…" : running ? "停止监听" : "开始监听";
        SlaveStart.IsEnabled = StopListener.IsEnabled = !stopping;
        StopListener.Visibility = running && !SlaveSelected ? Visibility.Visible : Visibility.Collapsed;
        SlaveLink.IsEnabled = running && !stopping && tcp && _busCancel == null && (_tcp == null || _linkedSlave) && AreaIndex < 4;
        SlaveInfo.Text = running ? $"从站监听中   ·   {(_slave!.Endpoint?.ToString() ?? _session?.Options.PortName)}   ·   {_units.Count(s => s.Online)} 站在线"
            : SlaveSelected ? tcp ? "未监听   ·   127.0.0.1 仅允许本机连接" : "未监听   ·   监听期间独占当前串口" : "";
        ToolTipService.SetToolTip(SlaveInfo, SlaveInfo.Text);
    }

    private void ShowSlaveTotals()
    {
        var count = _lastSlave?.Counters ?? new SlaveCounters(0, 0, 0, 0, 0);
        BusTotals.Text = $"站点 {_units.Length}    ·    请求 {count.Total}    ·    应答 {count.Responded}    ·    异常 {count.Exceptions}    ·    未回复 {count.Silent}" +
            (SlaveProtocol.SelectedIndex == 0 ? $"    ·    TCP 连接 {count.Connections}" : "");
        BusActivity.Text = (_slave == null ? "未监听" : "监听中") + (_busCancel != null ? "   ·   主站运行中" : "");
    }

    private void SlaveTick()
    {
        if (_slave == null || !_slaveDrain.IsCompleted || Environment.TickCount64 < _slaveRefresh) return;
        _slaveRefresh = Environment.TickCount64 + 150;
        if (_slave.Completion.IsCompleted) { _ = StopSlave(); return; }
        if (!SlaveSelected || BusLayout.Visibility != Visibility.Visible) return;
        var count = _slave.Counters;
        if (count == _previousSlave && _motionChanges == _bank.Changes) return;
        _motionChanges = _bank.Changes;
        _previousSlave = count;
        RenderSlave();
    }

    private async void ToggleSlave(object sender, RoutedEventArgs args)
    {
        if (_closed || _exiting || !_slaveDrain.IsCompleted) return;
        if (_slave != null) { await StopSlave(); return; }
        if (ReferenceEquals(sender, StopListener)) return;
        if (!_units.Any(u => u.Online)) { Notify("请至少启用一个站号。"); return; }
        try
        {
            Notice.IsOpen = false;
            if (SlaveProtocol.SelectedIndex == 0)
            {
                if (!IPAddress.TryParse(BindAddress.Text.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                    !int.TryParse(BindPort.Text, out int port) || port is < 1 or > 65535)
                    throw new ArgumentException("请填写本机 IPv4 地址及 1 至 65535 的监听端口。");
                if (!IPAddress.IsLoopback(ip))
                {
                    var confirm = Dialog("允许网络主站读写模拟数据？",
                        $"将监听 {ip}:{port}。可访问此地址的其他设备能够读写模拟线圈与保持寄存器。仅本机联调请使用 127.0.0.1。", "开始监听");
                    confirm.DefaultButton = ContentDialogButton.Close;
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closed || _exiting) return;
                }
                _slave = SlaveHost.Listen(_bank, ip, port);
            }
            else
            {
                if (!CanSend || _answer != null || _session == null || _session.Options.IsLocal)
                    throw new ArgumentException("请先连接物理串口，并停止该串口的主站、自动应答和其他发送任务。");
                var mode = SlaveProtocol.SelectedIndex == 1 ? ModbusMode.Rtu : ModbusMode.Ascii;
                _slave = SlaveHost.ListenSerial(_bank, mode, _session, _vm.Log);
                _slaveSerial = true;
            }
            _lastSlave = _slave;
            FreezeSlave.IsChecked = false;
            _previousSlave = null;
            UpdateSend();
            RenderSlave();
        }
        catch (Exception ex) { Notify("从站启动失败。" + ex.Message); }
    }

    private Task StopSlave()
    {
        if (!_slaveDrain.IsCompleted) return _slaveDrain;
        if (_slave == null) return Task.CompletedTask;
        _slaveDrain = FinishSlave(_slave);
        UpdateSlaveControls();
        return _slaveDrain;
    }

    private async Task FinishSlave(SlaveHost host)
    {
        await Task.Yield();
        if (_linkedSlave)
        {
            await StopBus();
            _tcp?.Dispose();
            _tcp = null;
            _linkedSlave = false;
            foreach (var g in _groups) g.State = "本机从站已停止，保留上次读取数据。";
        }
        await host.DisposeAsync();
        _slave = null;
        _slaveSerial = false;
        SaveSlave();
        if (_closed || _exiting) return;
        if (host.Failure != null) Notify("从站监听已停止。" + host.Failure.Message);
        UpdateSend();
        RenderSlave();
        RenderBus();
        // The drain task becomes complete only after this continuation returns.
        DispatcherQueue.TryEnqueue(() => { if (!_closed) UpdateSlaveControls(); });
    }

    private void ToggleUnit(object sender, RoutedEventArgs args)
    {
        int unit = CurrentUnit.Unit;
        _bank.SetOnline(unit, SlaveOnline.IsChecked == true);
        LoadUnits(unit);
        SaveSlave();
        UpdateSlaveControls();
    }
}
