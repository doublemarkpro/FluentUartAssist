using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FluentUartAssist;

public sealed class ReplayRow(ReplayPoint point, int mode)
{
    public ReplayPoint Point => point;
    public string Stamp => point.Ms.ToString("0.###");
    public string Label => point.Entry.Channel + " " + (point.Entry.Direction?.ToString() ?? "状态");
    public string DataPreview => point.Entry.Format(mode, 150);
}

public sealed partial class MainWindow
{
    private static readonly double[] PlayRates = [.25, .5, 1, 2, 5, 10];
    private readonly BenchRecorder _benchRecorder = new();
    private BenchReplay _replay = new([]);
    private ReplayPoint[] _pointsAll = [];
    private ReplayRow[] _playRows = [];
    private CancellationTokenSource? _benchSearch;
    private bool _benchRecording, _benchPlaying, _jointReady, _jointUpdating, _changingReplay, _unsavedReplay;
    private long _nextPreview, _playTick;
    private int _previewCount;
    private double _jointStart, _jointEnd = 1000, _cursorMs, _fullStart, _fullEnd = 1000;
    private BenchAlignment _alignment = new();
    // The replay chart requires a complete edge list, never the timeline placeholder.
    private LogicCapture? ReplayCapture => _series == null ? _capture : null;
    private LogicCapture? _jointCapture;
    private PowerLog? _jointPower;
    private bool Linked => _jointReady && JointLink.IsChecked == true;
    private LogicChannel? JointPin => JointChannel.SelectedIndex is int i && i >= 0 &&
        _jointCapture is { } c && i < c.Channels.Length ? c.Channels[i] : null;
    private PowerTrace? JointSignal => JointTrace.SelectedIndex is int i && i >= 0 &&
        _jointPower is { } p && i < p.Traces.Length ? p.Traces[i] : null;

    private void OpenJoint(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(JointLayout)) { NavJoint.IsChecked = false; return; }
        HideWorkspaces();
        NavJoint.IsChecked = true;
        JointLayout.Visibility = Visibility.Visible;
        SyncRail();
        EnsureJoint();
        JointSources();
        SizeJoint();
        DrawJoint();
    }

    private void EnsureJoint()
    {
        if (_jointReady) return;
        JointSource.ItemsSource = new[] { "全部", "串口", "网络" };
        JointDirection.ItemsSource = new[] { "方向", "RX", "TX" };
        JointMode.ItemsSource = new[] { "UTF-8", "GBK", "HEX" };
        JointSpeed.ItemsSource = PlayRates.Select(x => $"{x}×").ToArray();
        JointSpeed.SelectedIndex = 2;
        JointSource.SelectedIndex = JointDirection.SelectedIndex = 0;
        JointMode.SelectedIndex = (int)RxEncoding;
        JointSource.SelectionChanged += (_, _) => FilterReplay();
        JointDirection.SelectionChanged += (_, _) => FilterReplay();
        JointMode.SelectionChanged += (_, _) => { FilterReplay(); DrawJoint(); };
        JointQuery.TextChanged += (_, _) => FilterReplay(true);
        JointChannel.SelectionChanged += (_, _) => { if (!_jointUpdating) DrawJoint(); };
        JointTrace.SelectionChanged += (_, _) =>
        {
            if (_jointUpdating) return;
            if (Linked && JointSignal is { } trace) SelectPowerTrace(trace);
            DrawJoint();
        };
        JointSeek.ValueChanged += (_, e) =>
        {
            if (_jointUpdating) return;
            StopPlayback();
            MoveJoint(_fullStart + e.NewValue / 100000 * (_fullEnd - _fullStart));
        };
        JointGraph.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(JointWheel), true);
        _jointReady = true;
        JointSources(true);
        FilterReplay();
    }

    private void JointSources(bool reset = false)
    {
        if (!_jointReady || !reset && _jointCapture == ReplayCapture && _jointPower == _power) return;
        _jointUpdating = true;
        _jointCapture = ReplayCapture;
        _jointPower = _power;
        JointChannel.ItemsSource = ReplayCapture?.Channels.Select(ch => ch.Label).ToArray() ?? ["未载入 DSL"];
        JointTrace.ItemsSource = _power?.Traces.Select(t => t.Label).ToArray() ?? ["未载入 DLOG"];
        JointChannel.SelectedIndex = ReplayCapture == null ? 0 : Array.IndexOf(ReplayCapture.Channels, ReplayCapture.Channels.MaxBy(ch => ch.Edges.Length));
        JointTrace.SelectedIndex = _power == null ? 0 : Math.Max(0, Array.IndexOf(_power.Traces, _measuring));
        JointChannel.IsEnabled = ReplayCapture != null;
        JointTrace.IsEnabled = _power != null;
        JointLink.IsEnabled = ReplayCapture != null || _power != null;
        _alignment = _alignment with { LogicMs = _timeline?.Reference.LogicMs ?? 0, PowerSeconds = _timeline?.Reference.PowerSeconds ?? 0 };
        JointLink.IsChecked = _timeline != null;
        _jointUpdating = false;
        ResetJointRange();
    }

    private void ResetJointRange()
    {
        _fullStart = double.PositiveInfinity;
        _fullEnd = double.NegativeInfinity;
        void Include(double start, double end)
        {
            _fullStart = Math.Min(_fullStart, start);
            _fullEnd = Math.Max(_fullEnd, end);
        }
        if (_pointsAll.Length > 0) Include(_benchRecording ? 0 : _pointsAll[0].Ms, _pointsAll[^1].Ms);
        if (ReplayCapture is { } c) Include(-_alignment.LogicMs, c.Ms(c.Count) - _alignment.LogicMs);
        if (_power is { } p) Include(-_alignment.PowerSeconds * 1000, ((p.Count - 1) * p.Interval - _alignment.PowerSeconds) * 1000);
        if (!double.IsFinite(_fullStart)) (_fullStart, _fullEnd) = (0, 1000);
        if (_fullEnd <= _fullStart) _fullEnd = _fullStart + 1;
        (_jointStart, _jointEnd) = (_fullStart, _fullEnd);
        _cursorMs = Math.Clamp(_cursorMs, _fullStart, _fullEnd);
        DrawJoint();
    }

    private void LoadReplay(BenchReplay replay, bool dirty, bool preview = false)
    {
        StopPlayback();
        bool keepZoom = preview && JointSpan < (_fullEnd - _fullStart) * .995;
        double span = JointSpan;
        _replay = replay;
        _unsavedReplay = dirty && replay.Events.Length != 0;
        if (!preview) _alignment = _alignment with { SerialMs = 0, NetworkMs = 0 };
        _pointsAll = replay.Map(_alignment);
        _cursorMs = _pointsAll.Length == 0 ? 0 : preview ? _pointsAll[^1].Ms : _pointsAll[0].Ms;
        ResetJointRange();
        if (keepZoom) JointView(_cursorMs - span, span, false);
        FilterReplay();
    }

    private void ReplayMenu(object sender, RoutedEventArgs args)
    {
        var menu = ButtonMenu.Create();
        void Item(string title, RoutedEventHandler click)
        {
            var item = new MenuFlyoutItem { Text = title, IsEnabled = !_changingReplay && !_benchRecording && !AnalysisBusy };
            item.Click += click;
            menu.Items.Add(item);
        }
        Item("读取当前串口与网络缓冲区", async (_, _) => await ReadReplay(null));
        Item("打开联合日志 (.fblog)…", async (_, _) => await PickReplay(null));
        Item("导入串口文本记录 (.txt)…", async (_, _) => await PickReplay(false));
        Item("导入串口 HEX 记录 (.txt)…", async (_, _) => await PickReplay(true));
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("打开逻辑采集 (.dsl / .fbwave)…", async (_, _) =>
        {
            EnsureLogic();
            await PickLogic();
            if (!_closed) JointSources();
        });
        Item("打开电源记录 (.dlog)…", async (_, _) =>
        {
            try
            {
                if (await PickOpen(".dlog") is not string file || _closed) return;
                EnsurePower();
                await LoadPowerAsync(file);
                if (!_closed) JointSources();
            }
            catch (Exception ex) { Notify(ex.Message); }
        });
        menu.ShowAt((FrameworkElement)sender);
    }

    private async Task<bool> ReplaceReplay()
    {
        if (!_unsavedReplay) return true;
        var confirm = Dialog("替换未保存的联合日志？", "当前日志尚未保存。如需保留，请取消并点击「保存日志」。", "替换");
        return await confirm.ShowAsync() == ContentDialogResult.Primary && !_closed;
    }

    private async Task PickReplay(bool? hex)
    {
        try
        {
            if (await PickOpen(hex == null ? ".fblog" : ".txt") is string path && !_closed)
                await ReadReplay(path, hex);
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async Task ReadReplay(string? path, bool? hex = null)
    {
        if (_changingReplay || _benchRecording || AnalysisBusy) return;
        _changingReplay = true;
        try
        {
            if (!await ReplaceReplay()) return;
            var net = _networkLog.ToArray();
            var replay = await Task.Run(() => path == null ?
                new BenchReplay(_vm.Log.Read().Entries.Select(BenchEvent.From).Concat(net.Select(BenchEvent.From))) :
                hex == null ? BenchReplay.Read(path) : BenchReplay.Import(path, hex.Value));
            if (_closed) return;
            if (replay.Events.Length == 0) throw new InvalidDataException("没有可载入的串口或网络记录。");
            LoadReplay(replay, path == null || hex != null);
            JointName.Text = path == null ? "当前缓冲区快照" : Path.GetFileName(path);
            if (path == null) Notify("只载入两侧仍保留的记录。要从头捕获，请先点击「开始记录」。", InfoBarSeverity.Informational);
        }
        catch (Exception ex) { Notify("无法打开日志。" + ex.Message); }
        finally { _changingReplay = false; }
    }

    private async void ExportReplay(object sender, RoutedEventArgs args)
    {
        if (_changingReplay || _benchRecording || _replay.Events.Length == 0) return;
        _changingReplay = true;
        try
        {
            var file = await PickSave($"联合日志-{DateTime.Now:yyyyMMdd-HHmmss}", ".fblog", "FluentBench 联合日志");
            if (file == null || _closed) return;
            var snapshot = _replay;
            await Task.Run(() => snapshot.Save(file));
            if (_closed) return;
            _unsavedReplay = false;
            JointName.Text = Path.GetFileName(file);
            Notify("已保存全部串口与网络记录。日志包含原始数据，请妥善保管。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("日志保存失败。" + ex.Message); }
        finally { _changingReplay = false; }
    }

    private async void RecordBench(object sender, RoutedEventArgs args)
    {
        if (_changingReplay || _projectBusy) return;
        if (_benchRecording) { FinishBench(); return; }
        if (!await ReplaceReplay() || _closed || _benchRecording) return;
        _benchRecording = true;
        _previewCount = 0;
        _benchRecorder.Start(_vm.Log);
        JointDot.Visibility = Visibility.Visible;
        RecordJoint.Content = "停止记录";
        JointName.Text = "正在记录串口与网络";
        LoadReplay(new([]), false);
    }

    private void FinishBench()
    {
        _benchRecording = false;
        var replay = _benchRecorder.Stop();
        JointDot.Visibility = Visibility.Collapsed;
        RecordJoint.Content = "开始记录";
        JointName.Text = "本地记录 · 待保存";
        LoadReplay(replay, true);
        if (_benchRecorder.Status.Full) Notify("联合记录达到 20 万条或 64 MiB，已自动停止。请保存日志。", InfoBarSeverity.Warning);
    }

    private void JointTick()
    {
        if (!_jointReady) return;
        long now = Environment.TickCount64;
        if (_benchRecording && now >= _nextPreview)
        {
            _nextPreview = now + 350;
            var state = _benchRecorder.Status;
            if (state.Full) { FinishBench(); return; }
            if (JointLayout.Visibility == Visibility.Visible && _previewCount != state.Count)
            {
                _previewCount = state.Count;
                LoadReplay(_benchRecorder.Preview(), true, true);
            }
        }
        if (!_benchPlaying) return;
        double next = _cursorMs + (now - _playTick) * PlayRates[Math.Max(0, JointSpeed.SelectedIndex)];
        _playTick = now;
        MoveJoint(Math.Min(_fullEnd, next));
        if (next >= _fullEnd) StopPlayback();
    }

    private void StopPlayback()
    {
        if (!_benchPlaying) return;
        _benchPlaying = false;
        JointPlay.Content = "回放";
    }

    private void PlayJoint(object sender, RoutedEventArgs args)
    {
        if (_benchPlaying) { StopPlayback(); return; }
        if (_cursorMs >= _fullEnd) MoveJoint(_fullStart);
        _benchPlaying = true;
        _playTick = Environment.TickCount64;
        JointPlay.Content = "暂停";
    }

    private async void FilterReplay(bool debounce = false)
    {
        if (!_jointReady || _jointUpdating) return;
        _benchSearch?.Cancel();
        using var work = _benchSearch = new();
        var token = work.Token;
        string query = JointQuery.Text.Trim();
        int source = JointSource.SelectedIndex, dir = JointDirection.SelectedIndex, mode = JointMode.SelectedIndex;
        var points = _pointsAll;
        try
        {
            if (debounce) await Task.Delay(180, token);
            var rows = await Task.Run(() => points.Where(p =>
            {
                token.ThrowIfCancellationRequested();
                return (source <= 0 || (int)p.Entry.Source == source - 1) &&
                    (dir <= 0 || p.Entry.Direction == (Direction)(dir - 1)) && p.Entry.Matches(query, mode);
            }).Select(p => new ReplayRow(p, mode)).ToArray(), token);
            if (_closed || token.IsCancellationRequested) return;
            _jointUpdating = true;
            _playRows = rows;
            JointEvents.ItemsSource = rows;
            _jointUpdating = false;
            JointEmpty.Visibility = ShowFlash(rows.Length == 0);
            JointEmptyHint.Text = points.Length == 0 ? _benchRecording ? "等待串口或网络收发…" : "点击「载入」读取已有记录\n或「开始记录」捕获新的收发" : "没有符合条件的记录";
            JointStats.Text = _benchRecording ? $"记录中  ·  {_previewCount:N0} 条  ·  预览最近 1,000 条" :
                $"时间 (ms)   ·   {rows.Length:N0} / {points.Length:N0} 条   ·   只读回放";
            SelectAtCursor();
        }
        catch (OperationCanceledException) { }
        finally { if (_benchSearch == work) _benchSearch = null; }
    }

    private void JointRowClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is ReplayRow row) SeekEntry(row);
    }

    private void JointSelection(object sender, SelectionChangedEventArgs args)
    {
        if (!_jointUpdating && JointEvents.SelectedItem is ReplayRow row) SeekEntry(row);
    }

    private void SeekEntry(ReplayRow row)
    {
        StopPlayback();
        MoveJoint(row.Point.Ms, row);
    }

    private void PreviousEntry(object sender, RoutedEventArgs args) => StepEntry(-1);
    private void NextEntry(object sender, RoutedEventArgs args) => StepEntry(1);

    private void StepEntry(int offset)
    {
        if (_playRows.Length == 0) return;
        SeekEntry(_playRows[Math.Clamp(JointEvents.SelectedIndex + offset, 0, _playRows.Length - 1)]);
    }

    private void SelectAtCursor(ReplayRow? exact = null)
    {
        int lo = 0, hi = _playRows.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_playRows[mid].Point.Ms <= _cursorMs) lo = mid + 1; else hi = mid;
        }
        var selected = exact ?? (lo == 0 ? null : _playRows[lo - 1]);
        if (JointEvents.SelectedItem != selected)
        {
            _jointUpdating = true;
            JointEvents.SelectedItem = selected;
            if (selected != null) JointEvents.ScrollIntoView(selected);
            _jointUpdating = false;
        }
        var details = new List<string>();
        if (ReplayCapture is { } c && JointPin is { } pin)
        {
            long? n = _alignment.Sample(_cursorMs, c.Rate, c.Count);
            details.Add(n is long i ? $"CH{pin.Id}   {c.Ms(i):0.######} ms   {(pin.High(i) ? "高" : "低")}" : "逻辑   范围外");
            if (n.HasValue && _byPin.TryGetValue(pin.Id, out var frames))
            {
                int start = 0, end = frames.Length;
                while (start < end)
                {
                    int mid = (start + end) / 2;
                    if (frames[mid].Start <= n.Value) start = mid + 1; else end = mid;
                }
                if (start > 0 && frames[start - 1] is { } frame && frame.End > n.Value)
                    details.Add($"{frame.Bus}   {LogicText.Render(frame, 120)}");
            }
        }
        if (_power is { } p && JointSignal is { } trace)
        {
            int? n = _alignment.Position(_cursorMs, p.Interval, p.Count);
            details.Add(n is int i ? $"槽 {trace.Slot}   {i * p.Interval:0.########} s   {trace[i]:G7} {trace.Unit}" : "电源   范围外");
        }
        if (selected is { Point: var point })
        {
            var entry = point.Entry;
            details.Add($"{selected.Label}   {new DateTime(entry.UtcTicks, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}");
            details.Add($"事件 {point.Ms:0.######} ms   ·   相距 {_cursorMs - point.Ms:0.###} ms");
            if (entry.Endpoint != "") details.Add(entry.Endpoint);
            if (entry.Bytes.Length != 0) details.Add($"{entry.Bytes.Length:N0} B");
            details.Add(entry.Format(JointMode.SelectedIndex, 4096));
            if (entry.Bytes.Length != 0 && JointMode.SelectedIndex != 2) details.Add("HEX  " + entry.Format(2, 4096));
        }
        JointDetail.Text = details.Count == 0 ? "选择日志定位波形。滚轮缩放，拖动平移，双击全览。" : string.Join("\n", details);
    }
}
