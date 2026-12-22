using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private PowerLog? _power;
    private PowerTrace? _measuring;
    private string _powerFile = "";
    private int _powerFirst, _powerLast;
    private int? _m1, _m2;
    private double _powerY = 1;
    private bool _powerReady, _changingPower;
    private PowerDropTarget? _powerDropTarget;
    private CancellationTokenSource? _powerJob;
    private readonly HashSet<string> _powerHidden = [];
    private Dictionary<string, uint> _powerColors = [];
    private static string PowerColorsPath => LocalFiles.PathFor("dlog-colors.json");
    private bool HasMarkers => _m1 != null && _m2 != null;
    private (int Start, int End) PowerScope => _m1 is int a && _m2 is int b
        ? (Math.Min(a, b), Math.Max(a, b)) : (_powerFirst, _powerLast);

    private void OpenPower(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(PowerLayout)) { NavPower.IsChecked = false; return; }
        HideWorkspaces();
        PowerLayout.Visibility = Visibility.Visible;
        NavPower.IsChecked = true;
        SyncRail();
        EnsurePower();
        RefreshPowerTheme();
    }

    private void EnsurePower()
    {
        if (!_powerReady)
        {
            _powerReady = true;
            try
            {
                if (File.Exists(PowerColorsPath))
                    _powerColors = JsonSerializer.Deserialize<Dictionary<string, uint>>(File.ReadAllBytes(PowerColorsPath)) ?? [];
            }
            catch (Exception ex) { Notify("读取曲线颜色失败。" + ex.Message); }
            PowerMode.SelectionChanged += (_, _) => { _powerTap = default; PowerHints(); };
            PowerTarget.SelectionChanged += (_, _) =>
            {
                if (_changingPower || _power == null || PowerTarget.SelectedIndex < 0) return;
                _measuring = _power.Traces[PowerTarget.SelectedIndex];
                if (Linked && _jointPower == _power)
                {
                    _jointUpdating = true;
                    JointTrace.SelectedIndex = PowerTarget.SelectedIndex;
                    _jointUpdating = false;
                    DrawJoint();
                }
                if (_powerHidden.Remove(_measuring.Key)) BuildPowerLegend();
                UpdateLinkedTrace();
                QueuePowerDraw();
            };
            BindPowerPointers();
            PowerLayout.Loaded += (_, _) => SyncPowerDropTarget();
            // During reparenting WinUI can deliver the old Unloaded after the new Loaded.
            PowerLayout.Unloaded += (_, _) => { if (!PowerLayout.IsLoaded) ReleasePowerDropTarget(); };
            PowerLayout.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncPowerDropTarget());
            SyncPowerDropTarget();
            // File drops should also reach the page over controls with their own drag handlers.
            PowerLayout.AddHandler(UIElement.DragEnterEvent, new DragEventHandler(PowerDragOver), true);
            PowerLayout.AddHandler(UIElement.DragOverEvent, new DragEventHandler(PowerDragOver), true);
            PowerLayout.AddHandler(UIElement.DropEvent, new DragEventHandler(PowerDrop), true);
            Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(PowerShortcut), true);
            PowerSupply.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) SetSupply(this, new()); };
            foreach (var input in new[] { PowerM1, PowerM2 })
                input.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) SetPowerMarkers(this, new()); };
        }
    }

    private void PowerShortcut(object sender, KeyRoutedEventArgs args)
    {
        if (_power == null || PowerLayout.Visibility != Visibility.Visible || _powerJob != null ||
            args.Handled || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) ||
            FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or RichEditBox or ComboBox ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Count > 0) return;
        if (_powerDrag != PowerDrag.None)
        {
            if (args.Key != VirtualKey.Escape) return;
            CancelPowerDrag();
            PowerCursors.ReleasePointerCaptures();
            PowerOverview.ReleasePointerCaptures();
            args.Handled = true;
            return;
        }
        switch (args.Key)
        {
            case VirtualKey.Delete:
            case VirtualKey.Escape: ClearPowerMarkers(this, new()); break;
            case VirtualKey.R: PowerReset(this, new()); break;
            case VirtualKey.F: PowerFit(this, new()); break;
            default: return;
        }
        args.Handled = true;
    }

    private bool CanDropPower() => !_closed && !_exiting && !_projectBusy && _powerJob == null &&
        PowerLayout.Visibility == Visibility.Visible && PowerLayout.XamlRoot != null;

    private void ReleasePowerDropTarget()
    {
        _powerDropTarget?.Dispose();
        _powerDropTarget = null;
    }

    private void SyncPowerDropTarget()
    {
        ReleasePowerDropTarget();
        if (_closed || PowerLayout.Visibility != Visibility.Visible) return;
        // Wait for WinUI to finish attaching the page to its main or independent window.
        PowerLayout.DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !PowerLayout.IsLoaded || PowerLayout.Visibility != Visibility.Visible ||
                PowerLayout.XamlRoot == null || _powerDropTarget != null) return;
            _powerDropTarget = PowerDropTarget.Attach(PowerLayout, PowerDropHint, CanDropPower, ReceivePowerDrop);
        });
    }

    private async void ReceivePowerDrop(string? path)
    {
        if (!CanDropPower()) return;
        if (path == null) Notify("请拖入一个 .dlog 文件。");
        else await LoadPowerAsync(path);
    }

    private bool AcceptPowerDrop(DragEventArgs args)
    {
        if (!CanDropPower()) return false;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems) &&
            (args.Handled || !args.DataView.Contains(StandardDataFormats.Text))) return false;
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.Handled = true;
        return true;
    }

    private void PowerDragOver(object sender, DragEventArgs args)
    {
        if (AcceptPowerDrop(args)) args.DragUIOverride.Caption = "打开 DLOG 电源记录";
    }

    private static async Task<string?> PowerDropPathAsync(DataPackageView data)
    {
        if (!data.Contains(StandardDataFormats.StorageItems))
            return PowerDropData.TextPath(await data.GetTextAsync());
        return await data.GetStorageItemsAsync() is [var item] && item.IsOfType(StorageItemTypes.File)
            ? PowerDropData.FilePath(item.Path) : null;
    }

    private async void PowerDrop(object sender, DragEventArgs args)
    {
        if (!AcceptPowerDrop(args)) return;
        var pending = args.GetDeferral();
        string? path;
        try { path = await PowerDropPathAsync(args.DataView); }
        catch (Exception ex) { Notify("无法打开拖入的文件。" + ex.Message); return; }
        finally { pending.Complete(); }
        ReceivePowerDrop(path);
    }

    private async void PickPower(object sender, RoutedEventArgs args)
    {
        try { if (await PickOpen(".dlog") is string path) await LoadPowerAsync(path); }
        catch (Exception ex) { Notify("选择 DLOG 文件失败。" + ex.Message); }
    }

    private async Task RunPowerAsync(string text, Func<CancellationToken, Task> action)
    {
        if (_closed || _projectBusy || _powerJob != null) return;
        using var job = _powerJob = new();
        PowerActivity.Text = text;
        Notice.IsOpen = false;
        PowerProgress.Visibility = Visibility.Visible;
        PowerOpen.IsEnabled = PowerCopy.IsEnabled = PowerExport.IsEnabled = PowerBody.IsHitTestVisible = false;
        try { await action(job.Token); }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) { Notify(text + "失败。" + ex.Message); }
        finally
        {
            _powerJob = null;
            if (!_closed)
            {
                PowerBody.IsHitTestVisible = PowerOpen.IsEnabled = true;
                PowerExport.IsEnabled = _power != null;
                PowerCopy.IsEnabled = _power != null && HasMarkers;
                PowerProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void CancelPower(object sender, RoutedEventArgs args) => (_projectJob ?? _powerJob)?.Cancel();

    private Task LoadPowerAsync(string path) => RunPowerAsync("读取电源记录", async token =>
    {
        var log = await Task.Run(() => PowerLog.Open(path, token), token);
        token.ThrowIfCancellationRequested();
        SetTimeline(null);
        InstallPower(path, log);
    });

    private void InstallPower(string path, PowerLog log)
    {
        _power = log;
        _powerPath = path;
        _powerFile = System.IO.Path.GetFileName(path);
        PowerFilename.Text = _powerFile;
        _powerHidden.Clear();
        _powerFirst = 0; _powerLast = log.Count - 1; _powerY = 1;
        _powerTap = default;
        PowerChartHost.ShowMarkerCursor(false);
        _m1 = _m2 = null;
        PowerSupply.Text = log.Traces.FirstOrDefault(t => t.FixedVoltage != null)?.FixedVoltage?.ToString() ?? "";
        PowerSupplyRow.Visibility = log.NeedsVoltage ? Visibility.Visible : Visibility.Collapsed;
        PowerPeaks.IsEnabled = log.HasPeaks;
        PowerPeaks.IsChecked = false;
        PowerEmpty.Visibility = Visibility.Collapsed;
        PowerBody.Visibility = Visibility.Visible;
        string metadata = $"N6705   ·   {log.Count:N0} 点   ·   实际 {log.Duration:G8} s" +
            (log.PlannedSeconds is double plan ? $" / 计划 {plan:G8} s" : "") + $"   ·   间隔 {Engineering(log.Interval, "s")}" +
            (log.InstrumentDate == "" ? "" : "   ·   " + log.InstrumentDate) + (log.HasPeaks ? "   ·   含 min/max" : "") +
            (log.InvalidCount > 0 ? $"   ·   已跳过 {log.InvalidCount:N0} 个无效读数" : "");
        PowerFooter.Text = metadata;
        ToolTipService.SetToolTip(PowerFilename, _powerFile + "\n" + metadata);
        if (log.TrailingBytes > 0) Notify($"文件末尾有 {log.TrailingBytes} 字节不足一个完整采样点，已忽略。", InfoBarSeverity.Warning);
        SelectPowerTrace(log.Traces.FirstOrDefault(t => t.Unit == "W") ?? log.Traces[0]);
    }

    private void SelectPowerTrace(PowerTrace trace)
    {
        if (_power == null) return;
        _changingPower = true;
        _measuring = trace;
        if (!_projectBusy) JointSources();
        _powerHidden.Remove(trace.Key);
        PowerTarget.ItemsSource = _power.Traces.Select(t => t.Label + $" ({t.Unit})").ToArray();
        PowerTarget.SelectedIndex = Array.IndexOf(_power.Traces, trace);
        _changingPower = false;
        BuildPowerLegend();
        PowerHints();
        UpdateLinkedTrace();
        QueuePowerDraw();
    }

    private async void SetSupply(object sender, RoutedEventArgs args)
    {
        if (_power is not { } current) return;
        double? supply = null;
        if (!string.IsNullOrWhiteSpace(PowerSupply.Text))
        {
            if (!double.TryParse(PowerSupply.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value)
                || !(value is > 0 and <= 1_000_000)) { Notify("请输入有效的正电压，或留空取消。"); return; }
            supply = value;
        }
        await RunPowerAsync("计算功率", async token =>
        {
            var updated = await Task.Run(() => current.WithVoltage(supply, token), token);
            token.ThrowIfCancellationRequested();
            _power = updated;
            SelectPowerTrace(updated.Traces.FirstOrDefault(t => t.FixedVoltage != null) ??
                updated.Traces.FirstOrDefault(t => t.Slot == _measuring?.Slot && t.Unit == "A") ?? updated.Traces[0]);
        });
    }

    private SolidColorBrush TraceBrush(PowerTrace trace)
    {
        if (!_powerColors.TryGetValue(trace.Key, out uint rgb))
        {
            int index = Array.IndexOf(_power!.Traces, trace);
            uint[] palette = Root.ActualTheme == ElementTheme.Dark
                ? [0x77B6FF, 0x56DFBE, 0xFFB451, 0xC697FF, 0xFF819A, 0x59CDEF, 0xC5DC66, 0xFFA988, 0xA9A0FF, 0x96DBA1, 0xED8EC3, 0xB0C1CE]
                : [0x196BDB, 0x008469, 0xC26005, 0x8546C5, 0xC53655, 0x087D9F, 0x6B8911, 0xC55233, 0x4F52BF, 0x33813B, 0xAA427E, 0x526274];
            rgb = palette[Math.Max(0, index) % palette.Length];
        }
        return new(Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    private void BuildPowerLegend()
    {
        if (_power == null) return;
        PowerLegend.Children.Clear();
        foreach (var trace in _power.Traces)
        {
            var check = new CheckBox { Content = trace.Label + $" ({trace.Unit})", IsChecked = !_powerHidden.Contains(trace.Key),
                MinWidth = 0, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(check, trace.Model + "  " + trace.Label);
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true) _powerHidden.Remove(trace.Key);
                else
                {
                    var next = _power.Traces.FirstOrDefault(t => t != trace && !_powerHidden.Contains(t.Key));
                    if (next == null) { check.IsChecked = true; return; }
                    _powerHidden.Add(trace.Key);
                    if (_measuring == trace) PowerTarget.SelectedIndex = Array.IndexOf(_power.Traces, next);
                }
                QueuePowerDraw();
            };
            var chip = new Button { Width = 25, Height = 21, MinHeight = 0, MinWidth = 0, Padding = new Thickness(0),
                Background = TraceBrush(trace), CornerRadius = new CornerRadius(4) };
            ToolTipService.SetToolTip(chip, "更改曲线颜色");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, trace.Label + "颜色");
            chip.Click += async (_, _) =>
            {
                try
                {
                    var picker = new ColorPicker { Color = TraceBrush(trace).Color, IsAlphaEnabled = false, IsHexInputVisible = true };
                    var dialog = Dialog(trace.Label, new ScrollViewer { Content = picker, MaxHeight = Math.Max(200, Root.ActualHeight - 235) }, "应用");
                    dialog.SecondaryButtonText = "恢复默认";
                    var choice = await dialog.ShowAsync();
                    if (_closed || choice == ContentDialogResult.None) return;
                    var c = picker.Color;
                    if (choice == ContentDialogResult.Primary) _powerColors[trace.Key] = (uint)(c.R << 16 | c.G << 8 | c.B);
                    else _powerColors.Remove(trace.Key);
                    chip.Background = TraceBrush(trace);
                    QueuePowerDraw();
                    LocalFiles.Save(PowerColorsPath, _powerColors);
                }
                catch (Exception ex) { Notify("设置颜色失败。" + ex.Message); }
            };
            Grid.SetColumn(chip, 1);
            PowerLegend.Children.Add(new Grid { ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, Children = { check, chip } });
        }
    }

    private void RefreshPowerTheme()
    {
        BuildPowerLegend();
        QueuePowerDraw();
    }

    private void PowerHints()
    {
        bool box = PowerMode.SelectedIndex == 1;
        PowerClear.Content = box ? "清除选区" : "清除标记";
        PowerM1.PlaceholderText = PowerM2.PlaceholderText = box ? "拖动框选" : "双击波形";
        PowerTips.Text = (box ? "左拖框选，单击空白清除，右拖平移。" :
            "双击波形依次放置 M1、M2，再双击移动较近的标记。左拖平移。") +
            "拖动标签或竖线微调，右键可删除。滚轮缩放时间，Ctrl 或 Shift + 滚轮缩放幅值，R 全览。";
    }

    private static string Engineering(double n, string unit)
    {
        if (!double.IsFinite(n)) return "—";
        (double k, string prefix) = Math.Abs(n) switch
        {
            0 => (1, ""), < 1e-6 => (1e9, "n"), < 1e-3 => (1e6, "µ"), < 1 => (1e3, "m"),
            >= 1000 => (1e-3, "k"), _ => (1, "")
        };
        return $"{n * k:G6} {prefix}{unit}";
    }

    private static List<(string Label, string Value)> Measurements(PowerTrace trace, PowerMeasurement m)
    {
        var s = m.Stats;
        string Value(double n) => Engineering(n, trace.Unit);
        var rows = new List<(string, string)> {
            ("Δt", Engineering(m.Delta, "s")), ("1 / Δt", Engineering(1 / m.Delta, "Hz")),
            ("有效 / 总点数", $"{s.Valid:N0} / {m.Count:N0}"),
            ("平均", Value(s.Mean)), ("有效值", Value(s.Rms)), ("标准差", Value(s.Deviation)),
            ("均值线最小", Value(s.Min)), ("均值线最大", Value(s.Max)), ("峰峰值", Value(s.Max - s.Min))
        };
        rows.Add((trace.Unit == "W" ? "估算下限" : "采样最小", Value(s.PeakLow)));
        rows.Add((trace.Unit == "W" ? "估算上限" : "采样峰值", Value(s.PeakHigh)));
        if (trace.Unit == "A") rows.Add(("电量", double.IsFinite(m.Integral) ? $"{m.Integral / 3.6:G7} mAh" : "—"));
        if (trace.Unit == "V") rows.Add(("电压积分", Engineering(m.Integral, "V·s")));
        if (m.Power is { } power)
        {
            rows.Add(("平均功率", Engineering(power.Mean, "W")));
            rows.Add(("能量", Engineering(m.Energy, "J")));
            rows.Add(("电能", double.IsFinite(m.Energy) ? $"{m.Energy / 3.6:G7} mWh" : "—"));
        }
        return rows;
    }

    private void ShowPowerNumbers()
    {
        if (_power is not { } log || _measuring is not { } trace) return;
        PowerCopy.IsEnabled = HasMarkers && _powerJob == null;
        DeletePowerM1.IsEnabled = _m1 != null;
        DeletePowerM2.IsEnabled = _m2 != null;
        PowerClear.IsEnabled = _m1 != null || _m2 != null;
        PowerCopyRegion.IsEnabled = PowerFocus.IsEnabled = HasMarkers;
        string Seconds(int? index) => index is int n ? (n * log.Interval).ToString("G13") : "";
        if (PowerM1.FocusState == FocusState.Unfocused) PowerM1.Text = Seconds(_m1);
        if (PowerM2.FocusState == FocusState.Unfocused) PowerM2.Text = Seconds(_m2);
        var rows = new List<(string Label, string Value)>();
        if (_m1 is int a) rows.Add(("M1", Engineering(trace[a], trace.Unit)));
        if (_m2 is int b) rows.Add(("M2", Engineering(trace[b], trace.Unit)));
        if (HasMarkers) rows.AddRange(Measurements(trace, log.Measure(trace, _m1!.Value, _m2!.Value)));
        else if (rows.Count == 0)
        {
            var full = trace.Summarize(_powerFirst, _powerLast);
            rows.Add(("视窗平均", Engineering(full.Mean, trace.Unit)));
            rows.Add(("均值线最大", Engineering(full.Max, trace.Unit)));
            if (trace.HasPeaks) rows.Add((trace.Unit == "W" ? "估算上限" : "采样峰值", Engineering(full.PeakHigh, trace.Unit)));
        }
        else rows.Add(("待放置", _m1 == null ? "M1" : "M2"));

        var grid = PowerNumbers;
        if (grid.RowDefinitions.Count != rows.Count)
        {
            grid.Children.Clear(); grid.RowDefinitions.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock { Style = (Style)Root.Resources["Caption"] };
                var value = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                Grid.SetRow(label, i); Grid.SetRow(value, i); Grid.SetColumn(value, 1);
                grid.Children.Add(label); grid.Children.Add(value);
            }
        }
        for (int i = 0; i < rows.Count; i++)
        {
            ((TextBlock)grid.Children[i * 2]).Text = rows[i].Label;
            ((TextBlock)grid.Children[i * 2 + 1]).Text = rows[i].Value;
        }
        PowerRange.Text = $"视窗 {log.Interval * _powerFirst:G7} – {log.Interval * _powerLast:G7} s" +
            (HasMarkers ? "    Δt " + Engineering(Math.Abs(_m1!.Value - _m2!.Value) * log.Interval, "s") : "");
        if (_timeline is { } axis)
        {
            if (axis.LogicRange(_powerFirst, _powerLast) == null) PowerRange.Text = "超出逻辑采集范围  ·  " + PowerRange.Text;
            else if (axis.PowerRange(_left, _right) == null) PowerRange.Text = "显示邻近采样  ·  " + PowerRange.Text;
        }
        ToolTipService.SetToolTip(PowerRange, PowerRange.Text);
    }

    private void CopyPowerMeasurement(object sender, RoutedEventArgs args)
    {
        if (_power is not { } log || _measuring is not { } trace || _m1 is not int a || _m2 is not int b) return;
        var text = new StringBuilder().AppendLine($"{_powerFile}   {trace.Label}   {trace.Model}");
        if (log.InstrumentDate != "") text.AppendLine("采集时间  " + log.InstrumentDate);
        if (PowerAddTime.IsChecked) text.AppendLine($"记录时间  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine($"M1  {a * log.Interval:G13} s   {Engineering(trace[a], trace.Unit)}");
        text.AppendLine($"M2  {b * log.Interval:G13} s   {Engineering(trace[b], trace.Unit)}");
        foreach (var (name, value) in Measurements(trace, log.Measure(trace, a, b))) text.AppendLine(name + "  " + value);
        CopyValue(text.ToString());
    }

    private async void ExportPower(object sender, RoutedEventArgs args)
    {
        if (_power is not { } log) return;
        var (start, end) = PowerScope;
        await RunPowerAsync("导出电源数据", async token =>
        {
            var path = await PickSave(System.IO.Path.GetFileNameWithoutExtension(_powerFile), ".csv", "CSV 表格");
            if (path == null || _closed) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await Task.Run(() =>
                {
                    using var output = new StreamWriter(temp, false, new UTF8Encoding(true));
                    log.Export(output, start, end, token);
                }, token);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
                Notify($"已导出 {end - start + 1:N0} 个采样点。", InfoBarSeverity.Success);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        });
    }
}
