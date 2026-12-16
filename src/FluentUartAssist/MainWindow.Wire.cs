using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private FrameSpec _wireSpec = new();
    private WireParser? _offline;
    private string WirePath => LocalFiles.PathFor($"protocol-{_slot}.json");
    private readonly Lock _wireLock = new();
    private readonly Queue<WireFrame> _recent = new();
    private WireFrame[] _displayFrames = [];
    private PollMonitor _wireTrend = new();
    private LogConsumer? _wireRun;
    private PollCsv? _wireFile;
    private Task _wireDrain = Task.CompletedTask;
    private long _wireCount, _wireErrors, _wireAt;
    private bool _wireRendering;

    private void OpenWire(object sender, RoutedEventArgs args)
    {
        HideWorkspaces();
        WireLayout.Visibility = Visibility.Visible;
        Heading.Text = "协议解析";
        NavWire.IsChecked = true;
        SyncRail();
        if (_offline == null)
        {
            WireInput.Text = Packet.FormatHex(FrameSpec.Sample());
            WireField.SelectionChanged += (_, _) => DrawWire();
            WireCanvas.SizeChanged += (_, _) => DrawWire();
            WireHold.Unchecked += (_, _) => RefreshWire();
            try
            {
                if (File.Exists(WirePath))
                {
                    var spec = JsonSerializer.Deserialize<FrameSpec>(File.ReadAllBytes(WirePath)) ?? throw new InvalidDataException();
                    spec.Validate();
                    _wireSpec = spec;
                }
            }
            catch (Exception ex) { Notify("协议配置无效，已加载示例。" + ex.Message); }
            ApplyWire(_wireSpec, false);
        }
        RefreshWire();
    }

    private void ApplyWire(FrameSpec spec, bool save = true)
    {
        spec.Validate();
        if (save) LocalFiles.Save(WirePath, spec);
        _wireSpec = spec;
        ClearWire(this, new());
        string length = spec.FixedLength > 0 ? $"定长 {spec.FixedLength}" : $"长度 @{spec.LengthOffset} {spec.Adjustment:+0;-0;+0}";
        WireSummary.Text = $"{Packet.FormatHex(spec.Header)}    ·    {length}    ·    {(spec.Check == "" ? "无校验" : spec.Check)}";
        ToolTipService.SetToolTip(WireSummary, WireSummary.Text);
        var choices = spec.Fields.Where(f => !f.Textual).Select(f => f.Name).ToArray();
        WireField.ItemsSource = choices;
        WireField.SelectedIndex = choices.Length - 1;
        DrawWire();
    }

    private void ClearWire(object sender, RoutedEventArgs args)
    {
        lock (_wireLock)
        {
            _wireCount = _wireErrors = 0;
            _recent.Clear();
            _wireTrend = new();
        }
        _offline = new(_wireSpec);
        WireHold.IsChecked = false;
        RefreshWire();
    }

    private void AcceptFrame(WireFrame frame)
    {
        _wireFile?.Append(frame);
        lock (_wireLock)
        {
            _wireCount++;
            if (!frame.Valid) _wireErrors++;
            else _wireTrend.Append(frame.Time, frame.Values);
            if (_recent.Count >= 100) _recent.Dequeue();
            _recent.Enqueue(frame);
        }
    }

    private void TestWire(object sender, RoutedEventArgs args)
    {
        try
        {
            _offline!.Feed(CheckAlgorithm.Input(WireInput.Text, true), DateTime.Now, AcceptFrame);
            WireHold.IsChecked = false;
            RefreshWire();
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void DemoWire(object sender, RoutedEventArgs args)
    {
        if (await Dialog("载入温度帧示例", "替换当前帧规则和解析字段，并解析一条 25.5 °C 的示例帧。", "载入").ShowAsync() != ContentDialogResult.Primary || _closed) return;
        try
        {
            ApplyWire(new());
            WireInput.Text = Packet.FormatHex(FrameSpec.Sample());
            TestWire(sender, args);
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void ToggleWire(object sender, RoutedEventArgs args)
    {
        if (_wireRun != null) { await StopWire(); return; }
        WireToggle.IsEnabled = false;
        try
        {
            if (WireRecord.IsChecked == true)
            {
                if (await PickSave("Protocol-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), ".csv", "CSV 数据") is not string path || _closed || _exiting) return;
                _wireFile = new(path, true);
            }
            ClearWire(this, new());
            _wireRun = LogConsumer.ParseFrames(_vm.Log, _wireSpec, AcceptFrame);
            WireToggle.Content = "停止监听";
            SetWireEditing(false);
        }
        catch (Exception ex) { if (!_closed) Notify(ex.Message); }
        finally { if (!_closed) WireToggle.IsEnabled = true; }
    }

    private void SetWireEditing(bool enabled)
    {
        WireRecord.IsEnabled = WireRule.IsEnabled = enabled;
        WireManual.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        foreach (var control in WireTools.Children.OfType<Control>()) control.IsEnabled = enabled;
    }

    private Task StopWire()
    {
        if (_wireRun == null) return _wireDrain;
        var run = _wireRun;
        _wireRun = null;
        return _wireDrain = DrainWire(run);
    }

    private async Task DrainWire(LogConsumer run)
    {
        WireToggle.IsEnabled = false;
        try
        {
            await run.DisposeAsync();
            if (_wireFile != null) await _wireFile.DisposeAsync();
            if (run.Failure != null) Notify("监听已停止。" + run.Failure.Message);
        }
        catch (Exception ex) { Notify("协议记录未完整保存。" + ex.Message); }
        finally
        {
            _wireFile = null;
            WireToggle.Content = "监听串口 RX";
            SetWireEditing(true);
            WireToggle.IsEnabled = true;
            RefreshWire();
        }
    }

    private void WireTick()
    {
        if (_wireRun == null || Environment.TickCount64 < _wireAt) return;
        _wireAt = Environment.TickCount64 + 160;
        if (_wireRun.Completion.IsCompleted) { _ = StopWire(); return; }
        if (WireLayout.Visibility == Visibility.Visible && WireHold.IsChecked != true && Interlocked.Read(ref _wireCount) != _lastDrawn)
            RefreshWire();
    }

    private long _lastDrawn;
    private void RefreshWire()
    {
        if (WireHold.IsChecked == true) return;
        long bad;
        lock (_wireLock)
        {
            _lastDrawn = _wireCount;
            bad = _wireErrors;
            _displayFrames = _recent.Reverse().ToArray();
        }
        WireTotals.Text = $"{_lastDrawn} 帧  ·  {bad} 异常" + (_offline is { Pending: > 0 } ? $"  ·  缓存 {_offline.Pending} B" : "");
        _wireRendering = true;
        WireRows.ItemsSource = _displayFrames.Select(f => $"{f.Time:HH:mm:ss.fff}   {f.Bytes.Length} B   {f.Status}").ToArray();
        WireRows.SelectedIndex = _displayFrames.Length > 0 ? 0 : -1;
        _wireRendering = false;
        ShowWireValues();
        DrawWire();
    }

    private void SelectWireRow(object sender, SelectionChangedEventArgs args)
    {
        if (_wireRendering || WireRows.SelectedIndex < 0) return;
        WireHold.IsChecked = true;
        ShowWireValues();
    }

    private void ShowWireValues()
    {
        var row = _displayFrames.ElementAtOrDefault(WireRows.SelectedIndex);
        WireBytes.Text = row == null ? "" : Packet.FormatHex(row.Bytes);
        int index = WireValues.SelectedIndex;
        WireValues.ItemsSource = _wireSpec.Fields.Select((field, i) =>
        {
            var val = row?.Values.ElementAtOrDefault(i);
            return $"{field.Name}    {val?.Text ?? "—"} {field.Unit}     {field.Format}    {val?.Raw}    {val?.Status}";
        }).ToArray();
        if (index >= 0 && index < _wireSpec.Fields.Length) WireValues.SelectedIndex = index;
    }

    private void DrawWire()
    {
        WireCanvas.Children.Clear();
        WireValue.Text = WireRange.Text = "";
        if (WireField.SelectedItem is not string name || _wireSpec.Fields.FirstOrDefault(f => f.Name == name) is not { } field) return;
        TrendPoint[] values;
        lock (_wireLock) values = _wireTrend.Trend(name);
        DrawSeries(values, field.Unit, WireCanvas, WireRange, WireValue);
    }
}
