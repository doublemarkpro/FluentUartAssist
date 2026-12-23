using FluentUartAssist.Core;
using Microsoft.UI.Xaml;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    // Each log gets an independent, bounded history. The stream's partial frame
    // and trends survive switching back to the plain HEX button.
    private sealed class WireHistory
    {
        public long Count, Errors;
        public readonly Queue<WireFrame> Recent = new();
        public readonly PollMonitor Trend = new();
        public readonly Dictionary<string, PollMonitor> Branches = [];
        public WireExtraction? Summary;
        public string? FileName;
        public string Source = "";
        public SourceLine[] Lines = [];
        private int _fieldCount;

        public void Add(WireFrame frame, int commonFields)
        {
            Count++;
            if (!frame.Valid) Errors++;
            else if (frame.Layout is { Fields.Length: > 0 } branch)
            {
                Trend.Append(frame.Time, frame.Values.Take(commonFields));
                if (!Branches.TryGetValue(branch.Name, out var monitor))
                    Branches.Add(branch.Name, monitor = new());
                monitor.Append(frame.Time, frame.Values.Skip(commonFields));
            }
            else Trend.Append(frame.Time, frame.Values);
            if (frame.FirstLine != 0)
            {
                if (Count > 100_000 || (_fieldCount += frame.Values.Length) > 500_000)
                    throw new InvalidDataException("日志超过 10 万帧或 50 万个字段，请分段提取。");
            }
            else if (Recent.Count >= 100) Recent.Dequeue();
            Recent.Enqueue(frame);
        }
    }

    private bool CanExtractWire => !_closed && !_exiting && _extracting == null && !_wireChoosing &&
        _wireRun == null && _wireDrain.IsCompleted && _offline != null;

    private async void PickWireLog(object sender, RoutedEventArgs args)
    {
        if (CanExtractWire && await PickOpen(".txt", ".log") is { } file) await LoadWireLog(file);
    }

    private Task LoadWireLog(string? file)
    {
        if (file != null) return ExtractWireAsync(file);
        Notify("请拖入一个 .txt 或 .log 文件。");
        return Task.CompletedTask;
    }

    private async void ExtractWire(object sender, RoutedEventArgs args) => await ExtractWireAsync(null);

    private async Task ExtractWireAsync(string? path)
    {
        if (!CanExtractWire) return;
        var text = path == null ? WireInput.Text : "";
        if (path == null && string.IsNullOrWhiteSpace(text)) { Notify("请先粘贴日志或拖入 TXT、LOG 文件。"); return; }
        var spec = _wireSpec;
        using var cancel = _extracting = new CancellationTokenSource();
        EnableProtocolActions(false);
        ShowExtractionInfo();
        try
        {
            var result = new WireHistory { FileName = Path.GetFileName(path), Source = text };
            await Task.Run(() =>
            {
                void Add(WireFrame frame) => result.Add(frame, spec.Fields.Length);
                if (path == null) result.Summary = WireLogExtractor.Extract(spec, text, DateTime.Now, Add, cancel.Token);
                else (result.Source, result.Summary) = WireLogExtractor.ExtractFile(spec, path, DateTime.Now, Add, cancel.Token);
                result.Lines = IndexWireLog(result.Source, cancel.Token);
            }, cancel.Token);
            if (_closed || _exiting || cancel.IsCancellationRequested) return;
            _extracted = result;
            WireHold.IsChecked = false;
            RefreshWire();
            if (WireRows.SelectedItem != null) WireRows.ScrollIntoView(WireRows.SelectedItem);
            LocateWireSource(WireRows.SelectedIndex);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) { if (!_closed) Notify("提取报文失败。" + ex.Message); }
        finally
        {
            _extracting = null;
            if (!_closed)
            {
                EnableProtocolActions(true);
                ShowExtractionInfo();
            }
        }
    }

    private void ShowExtractionInfo()
    {
        var summary = _extracted?.Summary;
        WireEmptyLabel.Text = summary == null ? "等待解析完整帧" : "未找到当前协议的帧头";
        WireExtractInfo.Visibility = ShowFlash(_extracting != null || summary != null);
        if (_extracting != null) WireExtractInfo.Text = "正在提取报文，点击「清空」可取消…";
        else if (summary != null)
        {
            var check = _wireSpec.Check == "" && _wireSpec.WordCheck == null ? "未启用校验" : $"校验失败 {summary.CheckFailed}";
            string name = _extracted?.FileName ?? "智能提取";
            WireExtractInfo.Text = $"{name}    成功 {summary.Valid} 帧   ·   {check}   ·   长度无效 {summary.InvalidLength}" +
                $"   ·   不完整 {summary.Incomplete}   ·   忽略 {summary.IgnoredCharacters} 字符";
        }
        else WireExtractInfo.Text = "";
    }

    private static string WireSource(WireFrame frame) => frame.FirstLine == 0 ? $"{frame.Time:HH:mm:ss.fff}"
        : frame.FirstLine == frame.LastLine ? $"第 {frame.FirstLine} 行" : $"第 {frame.FirstLine}–{frame.LastLine} 行";
}
