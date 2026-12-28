using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private int _logicCopyRequest;

    private void SelectOneLogicRow(int index, bool scroll = true)
    {
        _listing = true;
        try
        {
            if (LogicList.SelectedItems.Count > 1) LogicList.SelectedItems.Clear();
            LogicList.SelectedIndex = index;
            if (scroll) LogicList.ScrollIntoView(LogicList.Items[index]);
        }
        finally { _listing = false; }
    }

    private LogicLine[] SelectedLogicLines() =>
        LogicList.SelectedItems.OfType<LogicRow>().Select(row => row.Line).ToArray();

    private void LogicRowsKey(object sender, KeyRoutedEventArgs e)
    {
        if (!IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.Shift)) return;
        if (e.Key is not (VirtualKey.C or VirtualKey.A)) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown || LogicList.Items.Count == 0) return;
        if (e.Key == VirtualKey.A) LogicList.SelectAll();
        else CopyLogicLines(SelectedLogicLines());
    }

    private void LogicRowsContext(UIElement sender, ContextRequestedEventArgs e)
    {
        bool positioned = e.TryGetPosition(LogicList, out var point);
        var item = LogicCopyTarget(e.OriginalSource as DependencyObject, positioned, point);
        if (item?.Content is not LogicRow row) return;
        e.Handled = true;
        var menu = LogicCopyMenu(row, item.IsSelected);
        if (positioned) menu.ShowAt(LogicList, point);
        else menu.ShowAt(item);
    }

    private ListViewItem? LogicCopyTarget(DependencyObject? source, bool positioned, Windows.Foundation.Point point)
    {
        while (source != null && source != LogicList && source is not ListViewItem)
            source = VisualTreeHelper.GetParent(source);
        if (source is ListViewItem item) return item;
        if (!positioned)
            return LogicList.SelectedIndex < 0 ? null : LogicList.ContainerFromIndex(LogicList.SelectedIndex) as ListViewItem;

        // A pointer request can originate from the list itself, including in a detached window.
        var hostPoint = LogicList.TransformToVisual(null).TransformPoint(point);
        return VisualTreeHelper.FindElementsInHostCoordinates(hostPoint, LogicList).OfType<ListViewItem>().FirstOrDefault();
    }

    private MenuFlyout LogicCopyMenu(LogicRow row, bool selected)
    {
        var line = row.Line;
        if (!selected)
        {
            SelectOneLogicRow(line.Index, scroll: false);
            ShowLogicDetail();
            ScheduleLogicDraw();
        }

        // Snapshot the visible selection before a search or a new decode can replace the rows.
        var lines = SelectedLogicLines();
        var menu = new MenuFlyout();
        void Add(string text, Action action, string shortcut = "")
        {
            var item = new MenuFlyoutItem { Text = text, KeyboardAcceleratorTextOverride = shortcut };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (lines.Length > 1)
            Add($"复制选中（{lines.Length:N0} 条）", () => CopyLogicLines(lines), "Ctrl+C");
        Add("复制此条", () => CopyLogicLines([line]), lines.Length == 1 ? "Ctrl+C" : "");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("仅复制数据", () => CopyLogicLines(lines, LogicCopyFormat.Data));
        Add("复制 HEX", () => CopyLogicLines(lines, LogicCopyFormat.Hex));
        return menu;
    }

    private async void CopyLogicLines(LogicLine[] lines, LogicCopyFormat format = LogicCopyFormat.Rows)
    {
        if (lines.Length == 0 || _closed) return;
        int request = ++_logicCopyRequest;
        try
        {
            string text = await Task.Run(() => LogicLine.Copy(lines, format));
            if (!_closed && request == _logicCopyRequest) CopyValue(text);
        }
        catch (Exception ex)
        {
            if (!_closed && request == _logicCopyRequest) Notify("复制报文失败。" + ex.Message);
        }
    }
}
