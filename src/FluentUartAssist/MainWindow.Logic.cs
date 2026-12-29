using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private LogicCapture? _capture;
    private LogicReport? _logic;
    private CancellationTokenSource? _logicJob;
    private CancellationTokenSource? _logicFilterJob;
    private LogicField[] _logicFields = [];
    private LogicField? _highlightField;
    private readonly DispatcherTimer _logicSearch = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _logicReady, _listing, _logicDrawPending;
    private long _left, _right, _a, _b, _rangeStart, _rangeEnd;
    private int[] _filterPins = [];
    private LogicFrame[] _listed = [];
    private readonly HashSet<int> _visiblePins = [];
    private int[] _logicOrder = [];
    private IEnumerable<int> VisibleLogicPins => _logicOrder.Where(_visiblePins.Contains);
    private readonly Dictionary<int, LogicFrame[]> _byPin = [];
    private FrameSpec? _importedLogic;
    private int _profileIndex;
    private bool _logicAuto;
    private static readonly string[] LogicEncodings = ["自动", "UTF-8", "GB2312 / GBK"];
    private LogicFrame? SelectedLogic => (LogicList.SelectedItem as LogicRow)?.Frame;
    private WireDisplay LogicFormat => (WireDisplay)Math.Max(0, LogicView.SelectedIndex);

    private sealed class LogicRow(int index, LogicFrame frame, string time, Brush color, string name)
    {
        public LogicFrame Frame => frame;
        public string Time => time;
        public string Source => name.Length == 0 ? frame.Source : $"CH{frame.Channel} {name}";
        public Brush Color => color;
        public Visibility Highlight => ShowFlash(frame.Protocol?.Valid == true && frame.Error == null);
        public string Hint => $"{Source} · {frame.Bus} · {frame.Status} · {frame.Symbols.Length} B · {frame.Meaning}\nShift 连选 · Ctrl 加选 · 右键或 Ctrl+C 复制";
        public LogicLine Line => new(index, Time, Source, frame);
        public string Preview => Line.Describe(90);
    }

    private void OpenLogic(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(LogicLayout)) { NavLogic.IsChecked = false; return; }
        HideWorkspaces();
        LogicLayout.Visibility = Visibility.Visible;
        NavLogic.IsChecked = true;
        SyncRail();
        EnsureLogic();
        PrepareSampling();
        if (_capture == null && _sampleStop == null && LogicDrawer.Visibility != Visibility.Visible)
            ShowAcquisition();
        LayoutLinked();
        ScheduleLogicDraw();
    }

    private void EnsureLogic()
    {
        if (!_logicReady)
        {
            _logicReady = true;
            LogicView.ItemsSource = WireDisplays;
            LogicView.SelectedIndex = 0;
            LogicView.SelectionChanged += (_, _) =>
            {
                if (LogicQuery.Text.Trim().Length != 0) ListLogic(true);
                else { ShowLogicDetail(); ScheduleLogicDraw(); }
            };
            LogicFilter.SelectionChanged += (_, _) => { if (!_listing) ListLogic(true); };
            LogicErrors.Click += (_, _) => ListLogic(true);
            LogicQuery.TextChanged += (_, _) =>
            {
                if (_listing) return;
                _logicFilterJob?.Cancel();
                _logicSearch.Stop();
                _logicSearch.Start();
                LogicExport.IsEnabled = LogicPrev.IsEnabled = LogicNext.IsEnabled = false;
            };
            _logicSearch.Tick += (_, _) => { _logicSearch.Stop(); if (!_closed) ListLogic(true); };
            InitLogicPointer();
        }
    }

    private async Task LogicWork(string activity, Func<CancellationToken, Task> work)
    {
        if (_logicJob != null || _sampleStop != null || _projectBusy || _closed) return;
        using var job = _logicJob = new();
        LogicOpen.IsEnabled = LogicBody.IsHitTestVisible = false;
        SetLogicToolsEnabled(false);
        LogicProgress.Visibility = Visibility.Visible;
        LogicBusy.Text = activity;
        Notice.IsOpen = false;
        try { await work(job.Token); }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) { Notify(activity + "失败。" + ex.Message); }
        finally
        {
            _logicJob = null;
            if (!_closed)
            {
                LogicOpen.IsEnabled = LogicBody.IsHitTestVisible = true;
                SetLogicToolsEnabled(true);
                LogicProgress.Visibility = Visibility.Collapsed;
                DslProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void CancelLogic(object sender, RoutedEventArgs args) => (_projectJob ?? _logicJob)?.Cancel();

    private static readonly string[] LogicFileTypes = [".dsl", ".fbwave", LogicSeries.Extension];

    private async void OpenCapture(object sender, RoutedEventArgs args) => await PickLogic();

    private Task PickLogic() => OpenLogicFile(null);

    private Task OpenLogicFile(string? path)
    {
        return LogicWork("读取采集文件", async token =>
        {
            path ??= await PickOpen(LogicFileTypes);
            if (path == null || _closed) return;
            if (path.EndsWith(LogicSeries.Extension, StringComparison.OrdinalIgnoreCase))
            {
                await OpenSeries(path, token);
                return;
            }
            var progress = path.EndsWith(".dsl", StringComparison.OrdinalIgnoreCase)
                ? BeginDslProgress("读取波形", path, token) : null;
            var (cap, bytes) = await Task.Run(() => (LogicCapture.Open(path, token, progress), new FileInfo(path).Length), token);
            token.ThrowIfCancellationRequested();
            SetTimeline(null);
            InstallCapture(path, cap, LogicReport.Prepare(cap));
            if (progress != null) ShowStorageSize($"DSL {RecordingPlan.Size(bytes)}");
        });
    }

    private enum CaptureOrigin { File, Acquisition, Interrupted }

    private void InstallCapture(string path, LogicCapture cap, LogicReport report, LogicPresentation? view = null,
        LogicSeries? series = null, LiveStrip? overview = null, CaptureOrigin origin = CaptureOrigin.File)
    {
        SampleFailure.IsOpen = false;
        DslResult.IsOpen = false;
        CloseSeries();
        ClosePausedPreview();
        EndChannelMove(false);
        _series = series;
        _seriesOverview = overview;
        if (series != null) ClearLogicPlot();
        ToolTipService.SetToolTip(LogicDecode, series == null ? "添加解码器，或使用已配置的解码器解析本次波形" :
            "添加解码器，或使用已配置的解码器解析当前视窗");
        _logicOrder = cap.Channels.Select(c => c.Id).Order().ToArray();
        _capture = cap;
        if (LogicDecode.IsChecked == true || _sampleStop == null && (LogicAcquire.IsChecked == true || LogicTrigger.IsChecked == true))
            ToggleLogicPane(this, new());
        SizeLogicToolbar();
        CancelLogicClick();
        RestorePresentation(view, origin != CaptureOrigin.File);
        _logicPath = path;
        if (!ReferenceEquals(_logic?.Plan, report.Plan)) _profileIndex = 0;
        report = RestoreDecoders(cap, report);
        _logicAuto = report.Plan.Buses.SequenceEqual(cap.Buses);
        _edgeTarget = null;
        _a = _left = _rangeStart = 0;
        _b = _right = _rangeEnd = cap.Count;
        _visiblePins.Clear();
        foreach (var ch in cap.Channels) if (series != null || ch.Edges.Length > 0) _visiblePins.Add(ch.Id);
        if (_visiblePins.Count == 0) _visiblePins.Add(cap.Channels[0].Id);
        if (view == null && cap.TriggerSample is long trigger)
        {
            AddTimeMark(trigger);
            _markerHistory.Reset();
            UndoMarks.IsEnabled = false;
        }
        LogicFile.Text = path.Length == 0 ? "未保存的波形" : System.IO.Path.GetFileName(path);
        ToolTipService.SetToolTip(LogicFile, LogicFile.Text);
        LogicEmpty.Visibility = Visibility.Collapsed;
        LogicBody.Visibility = Visibility.Visible;
        LogicScroll.ChangeView(null, 0, null, true);
        ShowBounds();
        SetLogicReport(report);
        if (!_projectBusy) JointSources();
    }

    private void SetLogicReport(LogicReport report, LogicFrame? keep = null)
    {
        _logic = report;
        _packetReport = null;
        _priorBusRow = null;
        PresentLogic(report, keep);
    }

    private void PresentLogic(LogicReport report, LogicFrame? keep = null, LogicFrame? focus = null)
    {
        LogicPacketBack.Visibility = ShowFlash(_packetReport != null);
        LayoutLinked();
        RefreshDecoderRows();
        _byPin.Clear();
        foreach (var group in report.Frames.GroupBy(x => x.Channel)) _byPin[group.Key] = group.ToArray();
        _filterPins = [-1, .. _byPin.Keys.Order()];
        string source = _logicAuto ? string.Join("    ·    ", report.Plan.Buses.GroupBy(x => x.Kind)
            .Select(g => g.Key == LogicKind.Uart ? "UART " + string.Join(" / ", g.Select(x => x.Baud).Distinct()) :
                g.Key == LogicKind.Spi ? "SPI" : "I²C")) : string.Join("   ", report.Plan.Buses.Select(x => x.Label));
        var spec = report.Plan.Protocol;
        string profile = spec == null ? report.Field?.Format ?? "" : spec.Name == "" ? "自定义协议" : spec.Name;
        LogicSummary.Visibility = ShowFlash(!report.Pending);
        LogicSummary.Text = report.TrialNotice + (report.Plan.Mixed ? "混合解析    ·    " : "") + source + (profile == "" ? "" : "    ·    " + profile);
        ToolTipService.SetToolTip(LogicSummary, string.Join("\n", report.Plan.Buses.Select(b => b.Label + " · " + b.Format).Append(profile)).Trim());
        if (_series != null) ShowSeriesState(_seriesState);
        if (keep != null)
        {
            ListLogic(keep: keep);
            return;
        }
        _listing = true;
        LogicFilter.ItemsSource = _filterPins.Select(i => i == -1 ? "全部" : $"CH{i}").ToArray();
        LogicFilter.SelectedIndex = 0;
        LogicErrors.IsChecked = false;
        if (LogicQuery.Text != "") LogicQuery.Text = "";
        _logicSearch.Stop();
        _listing = false;
        ListLogic(keep: focus);
    }

    private async void ListLogic(bool locate = false, LogicFrame? keep = null)
    {
        if (DisplayedLogic is not { } report || _capture is not { } cap || _listing) return;
        _logicSearch.Stop();
        _logicFilterJob?.Cancel();
        if (report.Pending)
        {
            _listed = [];
            LogicList.ItemsSource = null;
            LogicNoRows.Visibility = QualitySummary.Visibility = Visibility.Collapsed;
            LogicExport.IsEnabled = LogicPrev.IsEnabled = LogicNext.IsEnabled = false;
            ShowLogicDetail();
            LogicFooter.Text = _series is { } series
                ? $"全程 {LiveDuration(series.Count / (double)series.Rate)}   ·   {series.Rate / 1e6:0.######} MSa/s   ·   {series.Segments:N0} 段{(series.Incomplete ? "   ·   提前结束" : "")}   ·   {series.Path}"
                : $"{cap.Rate / 1e6:0.######} MSa/s   ·   {cap.Channels.Length} 通道   ·   {cap.Count:N0} 样点   ·   {cap.Ms(cap.Count):0.###} ms";
            ScheduleLogicDraw();
            return;
        }
        int i = LogicFilter.SelectedIndex;
        int pin = i < 0 ? -1 : _filterPins[i];
        bool errors = LogicErrors.IsChecked == true;
        string query = LogicQuery.Text.Trim();
        var format = LogicFormat;
        long start = _packetReport == null ? _rangeStart : 0, end = _packetReport == null ? _rangeEnd : cap.Count;
        if (query != "")
        {
            using var job = _logicFilterJob = new();
            LogicExport.IsEnabled = LogicPrev.IsEnabled = LogicNext.IsEnabled = false;
            try
            {
                var rows = await Task.Run(() => report.Filter(start, end, pin, errors, query, job.Token, format).ToArray(), job.Token);
                if (_closed || job.IsCancellationRequested) return;
                _listed = rows;
            }
            catch (OperationCanceledException) when (job.IsCancellationRequested) { return; }
            catch (Exception ex) { Notify("搜索失败。" + ex.Message); return; }
            finally { if (_logicFilterJob == job) _logicFilterJob = null; }
        }
        else _listed = report.Filter(start, end, pin, errors, "").ToArray();
        _listing = true;
        var names = cap.Channels.ToDictionary(c => c.Id, NamedChannel);
        LogicList.ItemsSource = _listed.Select((f, index) => new LogicRow(index, f, $"{cap.Ms(f.Start):0.000}", _channelInk[f.Channel],
            names[f.Channel])).ToArray();
        int selected = keep == null ? 0 : Array.FindIndex(_listed, f => ReferenceEquals(f.Symbols, keep.Symbols));
        LogicList.SelectedIndex = _listed.Length > 0 ? Math.Max(0, selected) : -1;
        if (keep != null && selected >= 0)
        {
            if (_packetReport != null)
            {
                LogicList.UpdateLayout();
                int above = Math.Clamp((int)(LogicList.ActualHeight / 32) / 4, 0, 3);
                LogicList.ScrollIntoView(LogicList.Items[Math.Max(0, selected - above)], ScrollIntoViewAlignment.Leading);
            }
            else LogicList.ScrollIntoView(LogicList.SelectedItem);
        }
        _listing = false;
        LogicNoRows.Text = _listed.Length > 0 ? "" : _packetReport is { Frames.Length: 0 }
            ? "未匹配到报文，请核对选区、UART 参数和协议帧头" : report.EmptyReason ?? "范围或筛选条件内没有完整报文";
        ToolTipService.SetToolTip(LogicNoRows, LogicNoRows.Text);
        LogicNoRows.Visibility = _listed.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        LogicExport.IsEnabled = LogicPrev.IsEnabled = LogicNext.IsEnabled = _listed.Length > 0;
        string scope = _rangeStart == 0 && _rangeEnd == cap.Count ? "全程" : $"{cap.Ms(_rangeStart):0.######} – {cap.Ms(_rangeEnd):0.######} ms";
        if (_packetReport != null) scope = PacketScope(cap);
        int bad = _listed.Count(f => f.Status != "正常");
        QualitySummary.Visibility = ShowFlash(_listed.Length > 0);
        QualityLabel.Text = _listed.Length == 0 ? "" :
            $"当前列表  ·  正常 {100d * (_listed.Length - bad) / _listed.Length:0.##}%  ·  {bad:N0} 异常";
        string result = report.Failure != null ? "解码失败" :
            $"{_listed.Length:N0} 帧  ·  {bad:N0} 异常";
        if (_packetReport != null) result += $"  ·  {_listed.Count(f => f.Protocol?.Valid == true && f.Error == null):N0} 条协议报文";
        LogicFooter.Text = $"{result}     {scope}     " +
            $"{cap.Rate / 1e6:0.######} MSa/s   ·   {cap.Channels.Length} 通道   ·   {cap.Ms(cap.Count):0.###} ms   ·   离线";
        if (locate && _listed.Length > 0 && (query != "" || pin >= 0 || errors)) JumpLogic(0);
        else ShowLogicDetail();
        ScheduleLogicDraw();
    }

    private void LogicQueryKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (_logicSearch.IsEnabled) ListLogic(true);
        else if (LogicNext.IsEnabled) StepLogic(IsDown(VirtualKey.Shift) ? LogicPrev : LogicNext, new());
    }

    private void StepLogic(object sender, RoutedEventArgs args)
    {
        if (_listed.Length == 0) return;
        JumpLogic((LogicList.SelectedIndex + (ReferenceEquals(sender, LogicPrev) ? -1 : 1) + _listed.Length) % _listed.Length);
    }

    private void JumpLogic(int index)
    {
        SelectOneLogicRow(index);
        LocateLogicFrame();
    }

    private void ChooseLogicEncoding(object sender, RoutedEventArgs args)
    {
        if (SelectedLogic is not { Uart: { } uart } frame || _logic is not { } report || AnalysisBusy) return;
        var menu = ButtonMenu.Create();
        foreach (var mode in Enum.GetValues<LogicEncoding>())
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = LogicEncodings[(int)mode], IsChecked = uart.Mode == mode
            };
            item.Click += async (_, _) =>
            {
                if (_closed || _logic != report || mode == uart.Mode) return;
                await LogicWork("切换文本编码", async token =>
                {
                    var highlighted = _packetReport;
                    var revised = await Task.Run(() => report.WithEncoding(frame.Channel, mode, token), token);
                    var overlay = highlighted == null ? null :
                        await Task.Run(() => highlighted.WithEncoding(frame.Channel, mode, token), token);
                    token.ThrowIfCancellationRequested();
                    _logic = revised;
                    _packetReport = overlay;
                    PresentLogic(overlay ?? revised, frame);
                    RememberDecoders(revised);
                });
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(LogicCodec);
    }

    private void ShowLogicDetail()
    {
        _highlightField = null;
        _logicFields = [];
        LogicFieldChoice.Visibility = Visibility.Collapsed;
        LogicCodec.Visibility = Visibility.Collapsed;
        LogicView.Visibility = Visibility.Visible;
        LogicValues.ItemsSource = null;
        LogicMeaning.Text = LogicDetail.Text = LogicRaw.Text = LogicTextData.Text = "";
        LogicMeaning.Visibility = LogicRaw.Visibility = LogicTextData.Visibility = Visibility.Collapsed;
        FindScroll(LogicValues)?.ChangeView(null, 0, null, true);
        LogicPacketSingle.Visibility = ShowFlash(_packetReport == null && SelectedLogic is { Bus: "UART", Protocol: null });
        SizePacketTitle();
        if (_capture is not { } cap || DisplayedLogic is not { } report || SelectedLogic is not { } f) return;
        if (f.Uart is { } uart && report.Field == null)
        {
            LogicView.Visibility = Visibility.Collapsed;
            LogicCodec.Visibility = Visibility.Visible;
            LogicCodecText.Text = uart.Mode == LogicEncoding.Auto ? $"自动 · {uart.Label}" : LogicEncodings[(int)uart.Mode];
            ToolTipService.SetToolTip(LogicCodec, $"切换 CH{f.Channel} 的文本编码。自动模式逐帧尝试 UTF-8，再试 GB2312 / GBK。");
        }
        var detail = new StringBuilder();
        bool shownInHeader = LogicCodec.Visibility == Visibility.Visible && f.Category == f.Uart?.Label;
        string category = f.Category == "" || shownInHeader ? "" : f.Category + "  ·  ";
        LogicMeaning.Text = f.Meaning;
        LogicMeaning.Visibility = ShowFlash(f.Meaning != "");
        detail.Append($"{ChannelLabel(cap.Channel(f.Channel))}  ·  {f.Bus}  ·  {category}{f.Symbols.Length} B");
        if (f.Status != "正常") detail.Append($"  ·  {f.Status}");
        detail.AppendLine($"  ·  {cap.Ms(f.End - f.Start):0.######} ms");
        detail.AppendLine($"{cap.Ms(f.Start):0.######} – {cap.Ms(f.End):0.######} ms");
        if (f.ResponseMs is double delay) detail.AppendLine($"首应答间隔  {delay:0.######} ms");
        LogicDetail.Text = detail.ToString().TrimEnd();
        detail.Clear();
        var fields = report.LocateFields(f, LogicFormat).ToArray();
        LogicValues.ItemsSource = fields.Select(x => x.Value).ToArray();
        _logicFields = fields.Where(x => x.Located).ToArray();
        if (_logicFields.Length > 0)
        {
            LogicFieldChoice.ItemsSource = new[] { "定位字段 · 整帧" }.Concat(_logicFields.Select(x =>
                $"{x.Value.Name}   {x.Value.Text} {x.Value.Unit}")).ToArray();
            LogicFieldChoice.SelectedIndex = 0;
            LogicFieldChoice.Visibility = Visibility.Visible;
        }
        var format = LogicText.Resolve(f);
        if (f.Uart is { Readable: true } text)
        {
            detail.Append(text.Raw);
            if (text.LineEnding == "") detail.AppendLine();
        }
        else if (f.Uart is { Mode: not LogicEncoding.Auto } failed)
            detail.AppendLine($"无法按 {LogicEncodings[(int)failed.Mode]} 显示为文本，请检查编码或串口参数。");
        if (format is not (LogicRadix.Hex or LogicRadix.Auto) && !(format == LogicRadix.Ascii && f.Uart?.Label == "ASCII"))
            detail.AppendLine(LogicText.Render(f, 4096));
        if (f.Bus == "I²C") detail.AppendLine(string.Join("  ", f.Symbols.Take(4096).Select(b => b.Nack ? "NACK" : "ACK")));
        string ending = f.Uart?.LineEnding ?? "";
        detail.AppendLine($"HEX · {f.Symbols.Length} B" + (ending == "" ? "" : $" · {ending}"));
        detail.Append(Packet.FormatHex(f.Symbols.Take(4096).Select(b => b.Value).ToArray()));
        if (f.Symbols.Length > 4096) detail.AppendLine("…（完整数据可导出 CSV）");
        // A ListView footer sits at the bottom of an empty list. Keep ordinary
        // bus data next to the timestamp, and place HEX below any decoded fields.
        var raw = fields.Length == 0 ? LogicTextData : LogicRaw;
        raw.Text = detail.ToString();
        raw.Visibility = Visibility.Visible;
    }

    private void LocateFieldRow(object sender, ItemClickEventArgs args)
    {
        int index = Array.FindIndex(_logicFields, x => ReferenceEquals(x.Value, args.ClickedItem));
        if (index < 0) return;
        if (LogicFieldChoice.SelectedIndex == index + 1 && SelectedLogic is { } frame)
            FocusLogic(frame, _logicFields[index].Start, _logicFields[index].End);
        else LogicFieldChoice.SelectedIndex = index + 1;
    }

    private void SelectLogicField(object sender, SelectionChangedEventArgs args)
    {
        if (SelectedLogic is not { } f) return;
        int i = LogicFieldChoice.SelectedIndex - 1;
        if (i < 0 && _highlightField == null) return;
        _highlightField = i >= 0 && i < _logicFields.Length ? _logicFields[i] : null;
        LogicValues.SelectedItem = _highlightField?.Value;
        if (_highlightField != null) LogicValues.ScrollIntoView(_highlightField.Value);
        else FindScroll(LogicValues)?.ChangeView(null, 0, null, true);
        FocusLogic(f, _highlightField?.Start ?? f.Start, _highlightField?.End ?? f.End);
    }

    private void SelectLogicFrame(object sender, SelectionChangedEventArgs args)
    {
        if (_listing) return;
        if (LogicList.SelectedItems.Count == 1 && args.AddedItems.Count > 0) LocateLogicFrame();
        else
        {
            // Extending or shrinking a selection for copying must not recenter the waveform.
            ShowLogicDetail();
            ScheduleLogicDraw();
        }
    }

    private void LogicRowClicked(object sender, ItemClickEventArgs args)
    {
        if (ReferenceEquals(LogicList.SelectedItem, args.ClickedItem) &&
            !IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Shift)) LocateLogicFrame();
    }

    private void LocateLogicFrame()
    {
        if (SelectedLogic is not { } f) return;
        ShowLogicDetail();
        FocusLogic(f, f.Start, f.End);
    }

    private int? _focusLane;

    private void FocusLogic(LogicFrame f, long start, long end)
    {
        _visiblePins.Add(f.Channel);
        _focusLane = f.Channel;
        SetView((start + end) / 2.0, (end - start) * 1.45);
        FollowLogicCursor(start);
    }

    private async void ExportLogic(object sender, RoutedEventArgs args)
    {
        if (DisplayedLogic is not { } report || _listed.Length == 0) return;
        var rows = _listed;
        var format = LogicFormat;
        await LogicWork("导出 CSV", async token =>
        {
            var path = await PickSave("逻辑分析", ".csv", "CSV 表格");
            if (path == null || _closed) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await Task.Run(() =>
                {
                    using var writer = new StreamWriter(temp, false, new UTF8Encoding(true));
                    report.WriteCsv(writer, rows, format, token);
                }, token);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
                Notify($"已导出 {rows.Length} 帧。", InfoBarSeverity.Success);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        });
    }

    private void SizeLogic(object sender, SizeChangedEventArgs args)
    {
        LogicFilter.Width = args.NewSize.Width < 720 ? 80 : 100;
        LogicDetailTitle.Text = args.NewSize.Width < 620 ? "详情" : "报文详情";
        LogicQuery.PlaceholderText = args.NewSize.Width < 720 ? "搜索" : "文本 / HEX / 字段";
        ArrangeLogicPanels();
        LayoutLinked();
        ScheduleLogicDraw();
    }
}
