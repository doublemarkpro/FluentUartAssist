using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private LogicSeries? _series;
    private LiveStrip? _seriesOverview;
    private SeriesPage? _seriesPage;
    private LogicViewport? _requestedPage;
    private LogicViewport? _drawnSeriesView;
    private bool SeriesViewPending => _series != null && _drawnSeriesView != CurrentView;
    private CancellationTokenSource? _seriesRead;
    private string _seriesState = "概览";

    private LogicCapture? VisibleDetail => _series == null ? _capture :
        _seriesPage is { } page && page.Covers(CurrentView) ? page.Detail : null;

    private bool HasTransitions(LogicChannel ch) => _series?.Active(ch.Id) ?? ch.Edges.Length > 0;

    private void CloseSeries()
    {
        CancelSeriesRead();
        _series?.Dispose();
        _series = null;
        _seriesOverview = null;
        _seriesPage = null;
        _drawnSeriesView = null;
        _focusLane = null;
        _seriesState = "概览";
    }

    private void CancelSeriesRead()
    {
        _requestedPage = null;
        _seriesRead?.Cancel();
        if (_closed) _pulseRead?.Cancel();
        else HidePulse();
    }

    private async Task OpenSeries(string file, CancellationToken token, LogicViewport? previous = null)
    {
        var series = await Task.Run(() => LogicSeries.Open(file, token), token);
        try
        {
            var full = new LogicViewport(0, series.Count);
            var overview = await Task.Run(() => series.View(full, token), token);
            if (_closed || _exiting || token.IsCancellationRequested) return;
            SetTimeline(null);
            var cap = series.Timeline();
            InstallCapture("", cap, LogicReport.Prepare(cap, _logic), series: series, overview: overview);
            if (previous is { } view && view.Right <= series.Count) (_left, _right) = view;
            LogicFile.Text = Path.GetFileName(file);
            ToolTipService.SetToolTip(LogicFile, file);
            ScheduleLogicDraw();
        }
        finally
        {
            if (_series != series) series.Dispose();
        }
    }

    // The timeline and markers outlive each page. Only the signal data changes on a pan.
    private bool PrepareSeriesPage(LogicSeries series, LogicViewport view)
    {
        if (_requestedPage == view) return _seriesPage?.Covers(view) == true;
        _seriesRead?.Cancel();
        _requestedPage = view;
        if (SeriesPage.Cached(view, _seriesPage, _seriesOverview) is { } ready)
        {
            _seriesPage = ready;
            ShowSeriesState();
            return true;
        }
        LoadSeriesPage(series, view);
        return false;
    }

    private async void LoadSeriesPage(LogicSeries series, LogicViewport view)
    {
        using var read = _seriesRead = new();
        var token = read.Token;
        try
        {
            // Start immediately. Delay the indicator, not the read, on quick jumps.
            var load = Task.Run(() => series.Page(view, token), token);
            if (await Task.WhenAny(load, Task.Delay(150, token)) != load &&
                !token.IsCancellationRequested && !_closed && view == CurrentView)
                ShowSeriesState("读取中…");
            var page = await load;
            if (_closed || token.IsCancellationRequested || series != _series) return;
            if (view != CurrentView) { _requestedPage = null; return; }
            _seriesPage = page;
            ShowSeriesState();
            ScheduleLogicDraw();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && !_closed && series == _series)
            {
                if (view != CurrentView) { _requestedPage = null; return; }
                // Keep hit testing and measurements aligned with the visible trace.
                var fallback = _drawnSeriesView ?? new LogicViewport(0, series.Count);
                if (_seriesPage?.Covers(fallback) != true)
                {
                    fallback = new(0, series.Count);
                    _seriesPage = new(fallback, null, _seriesOverview);
                }
                (_left, _right) = fallback;
                _requestedPage = fallback;
                _focusLane = null;
                ShowSeriesState();
                ScheduleLogicDraw();
                Notify("目标区间读取失败，已保留可用波形。" + ex.Message, InfoBarSeverity.Warning);
            }
        }
        finally { if (_seriesRead == read) _seriesRead = null; }
    }

    private void ShowSeriesState(string? status = null)
    {
        if (_series is not { } series || _logic == null) return;
        _seriesState = status ?? (VisibleDetail != null ? "原始波形" : "概览");
        string span = LiveDuration(CurrentView.Width / (double)series.Rate);
        string Time(long value) => _capture!.Ms(value).ToString("0.#########");
        string decoded = _logic.Pending ? "" : $"    ·    解码范围 {Time(_rangeStart)} – {Time(_rangeEnd)} ms";
        if (_packetReport != null) decoded = "    ·    " + PacketScope(_capture!);
        LogicSummary.Text = _logic.TrialNotice + $"长时记录    ·    视窗 {span}    ·    {_seriesState}{decoded}";
        LogicSummary.Visibility = Visibility.Visible;
        string buses = _logic.Pending ? "" : "\n" + string.Join("\n", _logic.Plan.Buses.Select(b => b.Label));
        ToolTipService.SetToolTip(LogicSummary, LogicSummary.Text + buses + "\n滚轮缩放，拖动平移，双击添加标记，点击解码解析当前视窗。");
    }

    private async Task<LogicReport> DecodeWave(LogicReport report, CancellationToken token, LogicViewport? selection = null)
    {
        var series = _series;
        var view = selection ?? CurrentView;
        var result = await Task.Run(() =>
        {
            FrameSpec? framing = null;
            if (report.Plan.Protocol == null && report.Plan.Buses.Any(b => b.Kind == LogicKind.Uart))
            {
                // A missing or invalid optional profile must not block raw decoding.
                try { framing = SessionProtocol(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                    InvalidDataException or ArgumentException or System.Text.Json.JsonException) { }
            }
            if (series == null) return report.Decode(token, framing);
            var input = series.DecoderInput(view, report.Plan, token);
            return new LogicReport(input, report.Plan, [], report.Field).Decode(token, framing);
        }, token);
        token.ThrowIfCancellationRequested();
        if (series != null) (_rangeStart, _rangeEnd) = view;
        return result;
    }

    private async void JumpSeriesEdge(LogicSeries series, int pin, long origin, bool forward)
    {
        await LogicWork("定位边沿", async token =>
        {
            long? edge = await Task.Run(() => series.AdjacentEdge(pin, origin, forward, token), token);
            if (_closed || token.IsCancellationRequested || _series != series) return;
            if (edge == null) { Notify($"CH{pin} 在该方向没有跳变。", InfoBarSeverity.Informational); return; }
            _edgeTarget = (pin, edge.Value);
            SetView(edge.Value, Math.Min(CurrentView.Width, 1 << 20));
            FollowLogicCursor(edge.Value);
        });
    }

    private IProgress<int> BeginDslProgress(string activity, string path, CancellationToken token)
    {
        string name = Path.GetFileName(path);
        void Update(int percent)
        {
            if (_closed || _logicJob?.Token != token) return;
            DslProgress.Value = percent;
            LogicBusy.Text = $"{activity} · {percent}% · {name}";
        }
        DslProgress.Visibility = Visibility.Visible;
        Update(0);
        return new Progress<int>(Update);
    }

    private void ShowDslResult(InfoBarSeverity severity, string title, string message, string? path = null)
    {
        if (_closed) return;
        DslResult.Severity = severity;
        DslResult.Title = title;
        DslResult.Message = message;
        DslShowFile.Tag = path;
        DslShowFile.Visibility = ShowFlash(path != null);
        DslResult.IsOpen = true;
    }

    private async void ShowSavedDsl(object sender, RoutedEventArgs args)
    {
        if (DslShowFile.Tag is not string path) return;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var folder = await file.GetParentAsync();
            var options = new Windows.System.FolderLauncherOptions();
            options.ItemsToSelect.Add(file);
            if (folder == null || !await Windows.System.Launcher.LaunchFolderAsync(folder, options))
                Notify("无法打开所在文件夹。" + path);
        }
        catch (Exception ex) { Notify("无法定位已保存的 DSL。" + ex.Message); }
    }

    private async void SaveLogicDsl(string scope, LogicViewport view)
    {
        if (_capture is not { } capture || AnalysisBusy || _liveSession != null) return;
        var series = _series;
        string source = series?.Path ?? _logicPath;
        string name = source.Length == 0 ? $"Logic-{DateTime.Now:yyyyMMdd-HHmmss}" : Path.GetFileNameWithoutExtension(source);
        string activity = $"保存{scope}波形";
        await LogicWork(activity, async token =>
        {
            try
            {
                // Ask for a path only. The destination is replaced only after closing the ZIP.
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(ActiveHandle))
                {
                    SuggestedFileName = $"{name}-{scope}",
                    DefaultFileExtension = ".dsl"
                };
                picker.FileTypeChoices.Add("DSView 逻辑波形", new[] { ".dsl" });
                if (await picker.PickSaveFileAsync() is not { Path: string path } || _closed) return;
                DslResult.IsOpen = false;
                if (source.Length > 0 && string.Equals(Path.GetFullPath(path), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("不能覆盖当前波形，请更换文件名。");
                var progress = BeginDslProgress(activity, path, token);
                long edges = await Task.Run(() => series != null
                    ? LogicDsl.Save(path, series, view, true, progress, token)
                    : LogicDsl.Save(path, capture, view, true, progress, token), token);
                bool dense = edges > LogicCapture.EdgeLimit;
                string message = dense ? path + "。跳变超过 1600 万次，请用 DSView 查看，或导出较短的片段供 FluentBench 打开。" : path;
                ShowDslResult(dense ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                    $"已保存{scope}波形 · 100% · {capture.Channels.Length} 通道 · {view.Width:N0} 样点", message, path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ShowDslResult(InfoBarSeverity.Informational, "已取消保存", "目标文件未更改。");
            }
            catch (Exception ex)
            {
                string reason = ex switch
                {
                    DirectoryNotFoundException => "文件夹不存在或已断开，请确认原始记录的位置并重新选择保存目录。",
                    UnauthorizedAccessException => "没有文件访问权限，请确认原始记录可读，并选择可写入的文件夹。",
                    IOException io when (io.HResult & 0xffff) is 39 or 112 => "磁盘空间不足，请清理空间或选择其他磁盘。",
                    IOException io when (io.HResult & 0xffff) is 32 or 33 => "文件正被其他程序占用，请关闭占用的程序或换一个文件名。",
                    _ => ex.Message
                };
                ShowDslResult(InfoBarSeverity.Error, activity + "失败", reason);
            }
        });
    }
}
