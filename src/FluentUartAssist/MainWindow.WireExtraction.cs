using FluentUartAssist.Core;
using Microsoft.UI.Xaml;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    // Each paste gets an independent, bounded history. The stream's partial frame
    // and trends survive switching back to the plain HEX button.
    private sealed class WireHistory
    {
        public long Count, Errors;
        public readonly Queue<WireFrame> Recent = new();
        public readonly PollMonitor Trend = new();
        public readonly Dictionary<string, PollMonitor> Branches = [];
        public WireExtraction? Summary;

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
            if (Recent.Count >= 100) Recent.Dequeue();
            Recent.Enqueue(frame);
        }
    }

    private async void ExtractWire(object sender, RoutedEventArgs args)
    {
        if (_extracting != null || _wireChoosing || _wireRun != null || !_wireDrain.IsCompleted) return;
        var text = WireInput.Text;
        if (string.IsNullOrWhiteSpace(text)) { Notify("请先粘贴需要提取报文的日志。"); return; }
        var spec = _wireSpec;
        using var cancel = _extracting = new CancellationTokenSource();
        EnableProtocolActions(false);
        ShowExtractionInfo();
        try
        {
            var result = new WireHistory();
            result.Summary = await Task.Run(() => WireLogExtractor.Extract(spec, text, DateTime.Now,
                frame => result.Add(frame, spec.Fields.Length), cancel.Token));
            if (_closed || _exiting || cancel.IsCancellationRequested) return;
            _extracted = result;
            WireHold.IsChecked = false;
            RefreshWire();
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
            WireExtractInfo.Text = $"智能提取    成功 {summary.Valid} 帧   ·   {check}   ·   长度无效 {summary.InvalidLength}" +
                $"   ·   不完整 {summary.Incomplete}   ·   忽略 {summary.IgnoredCharacters} 字符";
        }
        else WireExtractInfo.Text = "";
    }

    private static string WireSource(WireFrame frame) => frame.FirstLine == 0 ? $"{frame.Time:HH:mm:ss.fff}"
        : frame.FirstLine == frame.LastLine ? $"第 {frame.FirstLine} 行" : $"第 {frame.FirstLine}–{frame.LastLine} 行";
}
