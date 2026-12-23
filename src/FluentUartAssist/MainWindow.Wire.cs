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
    private WireHistory _streamHistory = new();
    private WireHistory? _extracted;
    private CancellationTokenSource? _extracting;
    private WireFrame[] _displayFrames = [];
    private FrameLayout? _shownLayout;
    private PayloadField[] _shownFields = [];
    private LogConsumer? _wireRun;
    private PollCsv? _wireFile;
    private Task _wireDrain = Task.CompletedTask;
    private long _wireAt;
    private bool _wireRendering;

    private void OpenWire(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(WireLayout)) { NavWire.IsChecked = false; return; }
        HideWorkspaces();
        WireLayout.Visibility = Visibility.Visible;
        Heading.Text = "协议解析";
        NavWire.IsChecked = true;
        SyncRail();
        if (_offline == null)
        {
            WireView.ItemsSource = WireDisplays;
            WireView.SelectedIndex = 0;
            WireView.SelectionChanged += (_, _) => ShowWireValues();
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
                else WireInput.Text = Packet.FormatHex(FrameSpec.Sample());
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
        string summary = $"{Packet.FormatHex(spec.Header)} · {length} · {CheckLabel(spec)}";
        WireSummary.Text = spec.Name == "" ? summary : $"{spec.Name} · {spec.Layouts.Length} 分支";
        ToolTipService.SetToolTip(WireSummary, spec.Name == "" ? summary : $"{WireSummary.Text}\n{summary}");
    }

    private void ClearWire(object sender, RoutedEventArgs args)
    {
        _extracting?.Cancel();
        _extracted = null;
        ResetWireSource();
        lock (_wireLock) _streamHistory = new();
        _offline = new(_wireSpec);
        WireHold.IsChecked = false;
        RefreshWire();
    }

    private void AcceptFrame(WireFrame frame)
    {
        _wireFile?.Append(frame);
        lock (_wireLock) _streamHistory.Add(frame, _wireSpec.Fields.Length);
    }

    private void TestWire(object sender, RoutedEventArgs args)
    {
        try
        {
            _offline!.Feed(CheckAlgorithm.Input(WireInput.Text, true), DateTime.Now, AcceptFrame);
            _extracted = null;
            ResetWireSource();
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
            ReplaceProtocol(new());
            WireInput.Text = Packet.FormatHex(FrameSpec.Sample());
            TestWire(sender, args);
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void ToggleWire(object sender, RoutedEventArgs args)
    {
        if (_wireChoosing || _extracting != null) return;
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
        if (WireLayout.Visibility == Visibility.Visible && WireHold.IsChecked != true && Interlocked.Read(ref _streamHistory.Count) != _lastDrawn)
            RefreshWire();
    }

    private long _lastDrawn;
    private void RefreshWire()
    {
        if (WireHold.IsChecked == true) return;
        long bad;
        lock (_wireLock)
        {
            var history = _extracted ?? _streamHistory;
            _lastDrawn = history.Count;
            bad = history.Errors;
            _displayFrames = history.Recent.Reverse().ToArray();
        }
        ShowExtractionInfo();
        WireTotals.Text = $"{_lastDrawn} 帧  ·  {bad} 异常" + (_extracted == null && _offline is { Pending: > 0 } ? $"  ·  缓存 {_offline.Pending} B" : "");
        _wireRendering = true;
        WireRows.ItemsSource = _displayFrames.Select(f =>
            $"{WireSource(f)}  {f.Bytes.Length} B  {f.Status}" +
            (!f.Valid || _wireSpec.Layouts.Length == 0 ? "" : "  ·  " + (f.Layout?.Name ?? "未匹配分支"))).ToArray();
        int selected = _extracted == null ? 0 : Math.Max(0, Array.FindIndex(_displayFrames, f => f.Valid));
        WireRows.SelectedIndex = _displayFrames.Length > 0 ? selected : -1;
        WireEmpty.Visibility = ShowFlash(_displayFrames.Length == 0);
        _wireRendering = false;
        ShowWireValues();
        DrawWire();
    }

    private void SelectWireRow(object sender, SelectionChangedEventArgs args)
    {
        if (_wireRendering || WireRows.SelectedIndex < 0) return;
        WireHold.IsChecked = true;
        ShowWireValues();
        LocateWireSource(WireRows.SelectedIndex);
    }

    private void ShowWireValues()
    {
        var row = _displayFrames.ElementAtOrDefault(WireRows.SelectedIndex);
        WireBytes.Text = row == null ? "" : Packet.FormatHex(row.Bytes);
        int index = WireValues.SelectedIndex;
        if (row?.Layout != _shownLayout || _shownLayout == null && _shownFields != _wireSpec.Fields)
        {
            _shownLayout = row?.Layout;
            _shownFields = _shownLayout == null ? _wireSpec.Fields : [.. _wireSpec.Fields, .. _shownLayout.Fields];
            string? previous = WireField.SelectedItem as string;
            var choices = _shownFields.Where(f => !f.Textual).Select(f => f.Name).ToArray();
            WireField.ItemsSource = choices;
            WireField.SelectedIndex = previous != null && choices.Contains(previous)
                ? Array.IndexOf(choices, previous) : choices.Length - 1;
            if (index >= _wireSpec.Fields.Length) index = -1;
        }
        var mode = (WireDisplay)Math.Max(0, WireView.SelectedIndex);
        WireValues.ItemsSource = _shownFields.Select((field, i) =>
            row != null && i < row.Values.Length ? field.Show(row.Values[i], row.Bytes, mode)
                : new DecodedValue(field.Name, field.Format, "", "—", field.Unit, "", null)).ToArray();
        if (index >= 0 && index < _shownFields.Length) WireValues.SelectedIndex = index;
    }

    private void DrawWire()
    {
        WireCanvas.Children.Clear();
        WireValue.Text = WireRange.Text = "";
        if (WireField.SelectedItem is not string name || _shownFields.FirstOrDefault(f => f.Name == name) is not { } field) return;
        TrendPoint[] values;
        lock (_wireLock)
        {
            var history = _extracted ?? _streamHistory;
            values = _shownLayout != null && _shownLayout.Fields.Contains(field)
                ? history.Branches.GetValueOrDefault(_shownLayout.Name)?.Trend(name) ?? [] : history.Trend.Trend(name);
        }
        DrawSeries(values, field.Unit, WireCanvas, WireRange, WireValue);
    }
}
