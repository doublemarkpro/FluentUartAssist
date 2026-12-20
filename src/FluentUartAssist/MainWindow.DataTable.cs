using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private double[] _dataLeft = [];
    private void ShowDataPage(FileReply page, string? file, long offset)
    {
        static int Span(string s) => s.Take(80).Sum(c => c < 128 ? 8 : 14);
        bool same = file != null && file == _dataInput && page.Columns.SequenceEqual(_dataPage?.Columns ?? []);
        double x = same ? DataScroll.HorizontalOffset : 0;
        _dataPage = page;
        _dataInput = file;
        _dataOffset = offset;
        DataColumns.Children.Clear();
        DataRows.Items.Clear();
        // Preserve the source sequence (including gaps) when the format already supplies one.
        int prefix = page.Columns.Contains("序号") ? 0 : 1;
        string[] titles = prefix == 0 ? page.Columns : ["序号", .. page.Columns];
        if (!same)
        {
            DataLocate.SelectedIndex = -1;
            DataLocate.ItemsSource = page.Columns;
        }
        double[] widths = titles.Select((t, i) => i < prefix ? Math.Max(62, Span(page.Total.ToString()) + 24d) :
            Math.Clamp(Math.Max(Span(t), page.Rows.Max(r => Span(r[i - prefix]))) + 26d, 100, 280)).ToArray();
        double spare = DataViewport.ActualWidth - widths.Sum() - 24;
        if (spare > 0) for (int i = prefix; i < widths.Length; i++) widths[i] += spare / (widths.Length - prefix);
        _dataLeft = new double[page.Columns.Length];
        double left = 0;
        for (int j = 0; j < titles.Length; j++)
        {
            if (j >= prefix) _dataLeft[j - prefix] = left;
            DataColumns.Children.Add(DataCell(titles[j], widths[j], true));
            left += widths[j];
        }
        for (int i = 0; i < page.Rows.Length; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (prefix != 0) row.Children.Add(DataCell((offset + i + 1).ToString(), widths[0], false));
            for (int j = 0; j < page.Columns.Length; j++)
                row.Children.Add(DataCell(page.Rows[i][j], widths[j + prefix], false));
            DataRows.Items.Add(row);
        }
        DataIndex.Text = (offset + 1).ToString();
        DataFileTitle.Text = file == null ? "生成预览" : Path.GetFileName(file);
        ToolTipService.SetToolTip(DataFileTitle, file ?? "前 5 条以内，尚未生成正式文件");
        DataStats.Text = (page.Trailing > 0 ? $"忽略残尾 {page.Trailing} B  ·  " : "") +
            $"{offset + 1:N0} – {offset + page.Rows.Length:N0} / {page.Total:N0} 条   ·   {page.Columns.Length} 列   ·   {page.RecordBytes} B/条   ·   文件头 {page.HeaderBytes} B";
        ToolTipService.SetToolTip(DataStats, DataStats.Text);
        DataRows.SelectedIndex = 0;
        DataRows.ScrollIntoView(DataRows.Items[0]);
        DataScroll.ChangeView(x, null, null, true);
    }

    private static TextBlock DataCell(string text, double width, bool heading)
    {
        var cell = new TextBlock
        {
            Text = text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0"),
            Width = width - 12, Margin = new Thickness(6, 0, 6, 0), FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        if (heading) cell.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (heading || text.Length > 14) ToolTipService.SetToolTip(cell, text);
        return cell;
    }

    private void LocateDataColumn(object sender, SelectionChangedEventArgs args)
    {
        int index = DataLocate.SelectedIndex;
        if ((uint)index >= _dataLeft.Length) return;
        DataScroll.ChangeView(index == 0 ? 0 : _dataLeft[index], null, null, true);
        DataLocate.SelectedIndex = -1;
    }

    private async void ShowDataHeader(object sender, RoutedEventArgs args)
    {
        if (_dataPage == null) return;
        try
        {
            var dialog = Dialog("文件头参数", new ScrollViewer
            {
                MaxHeight = 360, Content = new TextBlock { Text = _dataPage.Header, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            }, "", DataLayout);
            dialog.CloseButtonText = "关闭";
            await dialog.ShowAsync();
        }
        catch (Exception ex) { DataStatus(ex.Message, true); }
    }

    private void CopyDataDouble(object sender, DoubleTappedRoutedEventArgs args) => CopyDataRow(sender, new());
    private void CopyDataKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        CopyDataRow(sender, new());
        args.Handled = true;
    }

    private void CopyDataRow(object sender, RoutedEventArgs args)
    {
        if (_dataPage == null || DataRows.SelectedIndex < 0) return;
        try
        {
            var package = new DataPackage();
            package.SetText(string.Join('\t', _dataPage.Rows[DataRows.SelectedIndex]));
            Clipboard.SetContent(package);
            DataStatus($"已复制第 {_dataOffset + DataRows.SelectedIndex + 1} 条。");
        }
        catch (Exception ex) { DataStatus(ex.Message, true); }
    }

    private void PreviousData(object sender, RoutedEventArgs args) => GoToData(Math.Max(0, _dataOffset - 40));
    private void NextData(object sender, RoutedEventArgs args) => GoToData(_dataOffset + 40);
    private void DataIndexKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter) { args.Handled = true; JumpData(sender, new()); }
    }
    private void JumpData(object sender, RoutedEventArgs args)
    {
        if (long.TryParse(DataIndex.Text, out long n) && n > 0) GoToData(n - 1);
        else DataStatus("请输入从 1 开始的行号。", true);
    }

    private async void GoToData(long offset)
    {
        if (_dataInput == null || _dataPage == null || _dataWork != null) return;
        if (offset >= _dataPage.Total) { DataStatus("行号超过记录总数。", true); return; }
        string path = _dataInput, format = SelectedFormat.Id;
        await DataTask("正在定位…", async token =>
        {
            var page = await Task.Run(() => _dataEngine!.ReadAsync(format, path, offset, token), token);
            ShowDataPage(page, path, offset);
            DataStatus(path);
        });
    }
}
