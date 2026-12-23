using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed record SourceLine(int Number, int Start, int Length);
    private WireTextRange[] _wireHighlights = [];

    // Only materialize strings for visible rows. Split long HEX lines so that
    // scrolling to a byte range also works for a single line of many packets.
    private static SourceLine[] IndexWireLog(string text, CancellationToken token)
    {
        var rows = new List<SourceLine>();
        int number = 0, start = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            number++;
            int end = start + line.Length;
            do
            {
                if (rows.Count >= 500_000) throw new InvalidDataException("日志行数过多，请分段提取。");
                int next = Math.Min(end, start + 96);
                if (next < end)
                {
                    int split = text.AsSpan(next - 16, 16).LastIndexOf(' ');
                    if (split >= 0) next = next - 16 + split + 1;
                    if (char.IsHighSurrogate(text[next - 1])) next--;
                }
                rows.Add(new(number, start, next - start));
                start = next;
            } while (start < end);
            if (start + 1 < text.Length && text[start] == '\r' && text[start + 1] == '\n') start++;
            start++;
        }
        return rows.ToArray();
    }

    private void ShowSourceLine(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not SourceLine line) return;
        PaintSourceLine(args.ItemContainer.ContentTemplateRoot as Grid, line);
    }

    private void PaintSourceLine(Grid? row, SourceLine line)
    {
        if (row == null || _extracted is not { } log || line.Start + line.Length > log.Source.Length) return;
        bool continuation = line.Start > 0 && log.Source[line.Start - 1] is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029');
        ((TextBlock)row.Children[0]).Text = continuation ? "·" : line.Number.ToString();
        var content = (TextBlock)row.Children[1];
        content.TextHighlighters.Clear();
        content.Text = log.Source.Substring(line.Start, line.Length);
        TextHighlighter? marker = null;
        foreach (var span in _wireHighlights)
        {
            if (span.Start >= line.Start + line.Length) break;
            if (span.End <= line.Start) continue;
            int first = Math.Max(line.Start, span.Start);
            int end = Math.Min(line.Start + line.Length, span.End);
            if (end <= first) continue;
            marker ??= new TextHighlighter
            {
                Background = new SolidColorBrush(ColorOf(0xFFDC62)),
                Foreground = new SolidColorBrush(ColorOf(0x201900))
            };
            marker.Ranges.Add(new TextRange { StartIndex = first - line.Start, Length = end - first });
        }
        if (marker != null) content.TextHighlighters.Add(marker);
    }

    private void WireRowClicked(object sender, ItemClickEventArgs args)
    {
        // SelectionChanged does not fire for a repeat click on the current frame.
        if (Equals(args.ClickedItem, WireRows.SelectedItem)) LocateWireSource(WireRows.SelectedIndex);
    }

    private void LocateWireSource(int index)
    {
        if (_extracted is not { Lines.Length: > 0 } log) return;
        _wireHighlights = _displayFrames.ElementAtOrDefault(index)?.SourceRanges ?? [];
        WireInput.Visibility = WireHexButton.Visibility = WireExtract.Visibility = Visibility.Collapsed;
        WireSourceList.Visibility = WireBack.Visibility = Visibility.Visible;
        if (!ReferenceEquals(WireSourceList.ItemsSource, log.Lines)) WireSourceList.ItemsSource = log.Lines;
        int target = _wireHighlights.Length == 0 ? 0 : _wireHighlights[0].Start;
        int lo = 0, hi = log.Lines.Length;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) / 2;
            if (log.Lines[mid].Start <= target) lo = mid;
            else hi = mid;
        }
        WireSourceList.UpdateLayout();
        WireSourceList.ScrollIntoView(log.Lines[lo], ScrollIntoViewAlignment.Leading);
        if (WireSourceList.ItemsPanelRoot is not { } panel) return;
        foreach (var item in panel.Children.OfType<ListViewItem>())
            if (item.Content is SourceLine line) PaintSourceLine(item.ContentTemplateRoot as Grid, line);
    }

    private void ReturnWireInput(object sender, RoutedEventArgs args)
    {
        WireSourceList.Visibility = WireBack.Visibility = Visibility.Collapsed;
        WireInput.Visibility = WireHexButton.Visibility = WireExtract.Visibility = Visibility.Visible;
    }

    private void ResetWireSource()
    {
        ReturnWireInput(this, new());
        WireSourceList.ItemsSource = null;
        _wireHighlights = [];
    }
}
