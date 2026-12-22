using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private LogicSeries? _series;
    private LogicViewport _seriesView;
    private string? _returnSeries;
    private CancellationTokenSource? _seriesRead;
    private bool _settingPosition;
    private (double X, long First)? _seriesPan;

    private void CloseSeries()
    {
        _returnSeries = null;
        _seriesRead?.Cancel();
        _seriesPan = null;
        if (_series == null) return;
        _series.Dispose();
        _series = null;
        if (_closed) return;
        SeriesControls.Visibility = Visibility.Collapsed;
        ClearLivePreview();
        LogicEmpty.Visibility = Visibility.Visible;
        LogicFooter.Text = "离线分析";
        LogicFile.Text = "";
        LogicLink.IsEnabled = true;
    }

    private async Task OpenSeries(string file, CancellationToken token, LogicViewport? previous = null)
    {
        var series = await Task.Run(() => LogicSeries.Open(file, token), token);
        if (_closed || _exiting || token.IsCancellationRequested) { series.Dispose(); return; }
        CloseSeries();
        ClearLivePreview();
        SetTimeline(null);
        CancelLogicClick();
        _logicFilterJob?.Cancel();
        _capture = null;
        _logic = null;
        _logicPath = "";
        JointSources();
        _byPin.Clear();
        _listed = [];
        _series = series;
        _seriesView = previous is { } view && view.Right <= series.Count ? view : new(0, series.Count);
        if (LogicDecode.IsChecked == true || LogicMeasure.IsChecked == true) ToggleLogicPane(this, new());
        LogicBody.Visibility = LogicEmpty.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = SeriesControls.Visibility = Visibility.Visible;
        LiveBusy.IsActive = false;
        LiveHeading.Text = series.Incomplete ? "长时记录 · 提前结束" : "长时记录";
        LiveStop.Content = "关闭";
        LogicLink.IsEnabled = false;
        LogicFile.Text = Path.GetFileName(file);
        ToolTipService.SetToolTip(LogicFile, file);
        LogicFooter.Text = $"全程 {LiveDuration(series.Count / (double)series.Rate)}   ·   {series.Rate / 1e6:0.######} MSa/s   ·   {series.Segments:N0} 段   ·   {file}";
        SizeLogicToolbar();
        RefreshSeries();
    }

    private async void RefreshSeries()
    {
        if (_series is not { } series || _closed) return;
        _seriesRead?.Cancel();
        using var read = _seriesRead = new();
        var view = _seriesView;
        LiveAll.IsChecked = series.Count == view.Width;
        _settingPosition = true;
        SeriesPosition.IsEnabled = view.Width < series.Count;
        SeriesPosition.Value = view.Width == series.Count ? 0 : view.Left * 1e6 / (series.Count - view.Width);
        _settingPosition = false;
        SeriesAnalyze.IsEnabled = false;
        SeriesAnalyze.Content = view.Width > SampleTiming.MaxDepth ? "放大至可分析" : "分析视窗";
        try
        {
            var token = read.Token;
            await Task.Delay(32, token);
            var strip = await Task.Run(() => series.View(view, token), token);
            if (_closed || read.IsCancellationRequested || _series != series) return;
            DrawLiveStrip(strip);
            SeriesAnalyze.IsEnabled = true;
            string Time(long sample) => $"{sample / series.Rate / 3600:00}:{sample / series.Rate / 60 % 60:00}:{sample / (decimal)series.Rate % 60:00.########}";
            string start = Time(view.Left);
            string end = Time(view.Right);
            LiveStats.Text = $"{start} – {end}  ·  全程 {LiveDuration(series.Count / (double)series.Rate)}  ·  {series.Segments:N0} 段  ·  滚轮缩放，拖动平移，双击全览";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!read.IsCancellationRequested && !_closed)
            {
                LiveCanvas.Children.Clear();
                _shownStrip = null;
                LiveStats.Text = "此区间无法读取。" + ex.Message;
            }
        }
        finally { if (_seriesRead == read) _seriesRead = null; }
    }

    private void ZoomSeries(int direction, double fraction = .5)
    {
        if (_series == null) return;
        _seriesView = direction == 0 ? new(0, _series.Count) : _seriesView.Zoom(_series.Count, fraction, -direction * 240);
        RefreshSeries();
    }

    private void PanSeries(long left)
    {
        if (_series == null) return;
        long start = Math.Clamp(left, 0, _series.Count - _seriesView.Width);
        if (start == _seriesView.Left) return;
        _seriesView = new(start, start + _seriesView.Width);
        RefreshSeries();
    }

    private void SeriesLeft(object sender, RoutedEventArgs args) => PanSeries(_seriesView.Left - _seriesView.Width / 2);
    private void SeriesRight(object sender, RoutedEventArgs args) => PanSeries(_seriesView.Left + _seriesView.Width / 2);

    private void SeekSeries(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!_settingPosition && _series != null) PanSeries((long)Math.Round((_series.Count - _seriesView.Width) * (args.NewValue / 1e6)));
    }

    private void StartSeriesPan(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(LiveCanvas);
        if (_series == null || !point.Properties.IsLeftButtonPressed) return;
        _seriesPan = (point.Position.X, _seriesView.Left);
        LiveCanvas.CapturePointer(args.Pointer);
    }

    private void MoveSeriesPan(object sender, PointerRoutedEventArgs args)
    {
        if (_seriesPan is not { } pan) return;
        var point = args.GetCurrentPoint(LiveCanvas);
        PanSeries(pan.First + (long)Math.Round((pan.X - point.Position.X) * _seriesView.Width / Math.Max(1, LiveCanvas.ActualWidth - 50)));
    }

    private void EndSeriesPan(object sender, PointerRoutedEventArgs args)
    {
        if (_seriesPan == null) return;
        _seriesPan = null;
        LiveCanvas.ReleasePointerCapture(args.Pointer);
    }

    private async void AnalyzeSeries(object sender, RoutedEventArgs args)
    {
        if (_series is not { } series || AnalysisBusy) return;
        var view = _seriesView;
        if (view.Width > SampleTiming.MaxDepth)
        {
            _seriesView = LogicViewport.Fit(series.Count, (view.Left + view.Right) / 2d, SampleTiming.MaxDepth);
            RefreshSeries();
            return;
        }
        await LogicWork("读取视窗", async token =>
        {
            var cap = await Task.Run(() => series.Window(view, token).Wave(), token);
            if (series != _series || _closed || token.IsCancellationRequested) return;
            string file = series.Path;
            InstallCapture("", cap, LogicReport.Prepare(cap));
            _returnSeries = file;
            _seriesView = view;
            LogicFile.Text = "长时记录片段";
            SizeLogicToolbar();
            Notify($"视窗零点对应全程第 {view.Left:N0} 样点（{cap.Ms(view.Left):0.######} ms）。通过「文件」可返回全程。", InfoBarSeverity.Informational);
        });
    }

    private async void ReturnToSeries(object sender, RoutedEventArgs args)
    {
        if (_returnSeries is string file && !AnalysisBusy)
            await LogicWork("返回长时记录", token => OpenSeries(file, token, _seriesView));
    }

    private async void ExportSeriesWindow(object sender, RoutedEventArgs args)
    {
        if (_series is not { } series || AnalysisBusy || _seriesView.Width > SampleTiming.MaxDepth) return;
        var view = _seriesView;
        await LogicWork("导出视窗", async token =>
        {
            if (await PickSave("Wave", ".dsl", "逻辑波形") is not { } path || _closed) return;
            if (Path.GetFullPath(path).StartsWith(series.Path[..^LogicSeries.Extension.Length] + "-", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请使用其他文件名，不能覆盖原始分段。");
            await Task.Run(() => series.Window(view, token).Save(path, overwrite: true), token);
            Notify("视窗已保存。", InfoBarSeverity.Success);
        });
    }
}
