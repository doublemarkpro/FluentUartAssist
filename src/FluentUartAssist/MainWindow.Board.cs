using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private bool _boardDirty = true;
    private int _tileColumns;
    private readonly Dictionary<GroupState, Action> _paintGroup = [];

    private void AddReadGroup(object sender, RoutedEventArgs args) => ConfigureGroup(true);
    private async void LoadWorkbench()
    {
        await ReplaceTemplate(DeviceTemplate.WorkbenchDemo(), true);
        if (!_closed) BusViews.SelectedItem = OverviewTab;
    }

    private void BoardResized(object sender, SizeChangedEventArgs args)
    {
        if (_busReady && BusBoard.Visibility == Visibility.Visible && args.NewSize.Width > 0) RenderBoard();
    }

    private void ToggleTree(object sender, RoutedEventArgs args) => RenderBoard();

    private void OpenGroup(int index, int? field = null)
    {
        BusGroup.SelectedIndex = index;
        BusViews.SelectedItem = SelectedGroup.Group.Fields.Length == 0 ? RawTab : FieldTab;
        if (field is int i && i < FieldRows.Items.Count)
        {
            FieldRows.SelectedIndex = i;
            FieldRows.ScrollIntoView(FieldRows.Items[i]);
        }
    }

    private void OpenWatched(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is WatchRow row) OpenGroup(row.Index, row.FieldIndex);
    }

    private async void PickWatched(object sender, RoutedEventArgs args)
    {
        var list = new StackPanel { Spacing = 6, Width = 368 };
        var choices = new List<(GroupState Group, CheckBox[] Checks)>();
        foreach (var g in _groups)
        {
            var p = g.Group;
            if (p.Fields.Length == 0) continue;
            list.Children.Add(new TextBlock { Text = $"站 {p.Unit}   ·   {p.Name}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var boxes = p.Fields.Select(f => new CheckBox { Content = f.Name, IsChecked = f.Watched }).ToArray();
            foreach (var box in boxes) list.Children.Add(box);
            choices.Add((g, boxes));
        }
        if (choices.Count == 0) { Notify("请先在「解析字段」中添加字段。", InfoBarSeverity.Informational); return; }
        var dialog = Dialog("选择监视字段", new ScrollViewer { Content = list, MaxHeight = Math.Max(220, Root.ActualHeight - 240) }, "应用");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
        foreach (var (g, boxes) in choices)
            g.Group = g.Group with { Fields = g.Group.Fields.Select((f, i) => f with { Watched = boxes[i].IsChecked == true }).ToArray() };
        SaveTemplate();
        BusViews.SelectedItem = WatchTab;
        RenderBoard();
    }

    private void RenderBoard(GroupState? change = null)
    {
        bool watch = BusViews.SelectedItem == WatchTab;
        bool overview = BusViews.SelectedItem == OverviewTab;
        BusBoard.Visibility = watch || overview ? Visibility.Visible : Visibility.Collapsed;
        if (!watch && !overview) return;
        bool wide = BusBoard.ActualWidth >= 680;
        bool tree = overview && wide && TreeToggle.IsChecked == true;
        TreeToggle.Visibility = overview && wide ? Visibility.Visible : Visibility.Collapsed;
        DeviceTree.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        TileScroll.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        WatchRows.Visibility = watch ? Visibility.Visible : Visibility.Collapsed;
        WatchEmpty.Visibility = Visibility.Collapsed;
        if (watch)
        {
            var rows = _groups.SelectMany((g,i) => WatchRow.Read(g.Group, i, g.Bytes, g.LastGood, g.Failed, _schedule?.Paused(i))).ToArray();
            RefreshRows(WatchRows, rows);
            WatchEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            BoardSummary.Text = $"{rows.Length} 个字段   ·   工程值 / 原始字节 / 状态与采样时间";
            return;
        }

        int columns = BusBoard.ActualWidth - (tree ? 192 : 0) >= 780 ? 2 : 1;
        var devices = _groups.GroupBy(g => g.Group.Unit).OrderBy(d => d.Key).ToArray();
        BoardSummary.Text = $"{devices.Length} 个站   ·   {_groups.Count} 组   ·   {_groups.Count(g => g.Failed)} 组异常";
        if (_boardDirty || columns != _tileColumns)
        {
            _boardDirty = false;
            _tileColumns = columns;
            _paintGroup.Clear();
            Stations.Children.Clear();
            Tiles.Children.Clear();
            Tiles.RowDefinitions.Clear();
            Tiles.ColumnDefinitions.Clear();
            for (int i = 0; i < columns; i++) Tiles.ColumnDefinitions.Add(new());
            int next = 0;
            foreach (var device in devices)
            {
                var branch = new StackPanel { Spacing = 2 };
                var heading = new Button { Style = (Style)Root.Resources["Tool"], Content = $"⌄   站 {device.Key}    ({device.Count()})" };
                heading.Click += (_, _) =>
                {
                    bool open = branch.Visibility == Visibility.Visible;
                    branch.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
                    heading.Content = $"{(open ? "›" : "⌄")}   站 {device.Key}    ({device.Count()})";
                };
                Stations.Children.Add(heading);
                Stations.Children.Add(branch);
                foreach (var group in device)
                {
                    int index = _groups.IndexOf(group);
                    var link = new Button { Content = new TextBlock { Text = group.Group.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                        Margin = new Thickness(14,0,0,0), Style = (Style)Root.Resources["Tool"], HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left };
                    ToolTipService.SetToolTip(link, group.Group.Description);
                    var tile = MakeTile(group, index, link);
                    link.Click += (_, _) => { BusGroup.SelectedIndex = index; tile.StartBringIntoView(); };
                    branch.Children.Add(link);
                    if (next % columns == 0) Tiles.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    Grid.SetColumn(tile, next % columns);
                    Grid.SetRow(tile, next++ / columns);
                    Tiles.Children.Add(tile);
                }
            }
            change = null;
        }
        if (change != null && _paintGroup.TryGetValue(change, out var update)) update();
        else foreach (var paint in _paintGroup.Values) paint();
    }

    private Grid MakeTile(GroupState g, int index, Button link)
    {
        var tile = new Grid { Style = (Style)Root.Resources["Panel"], Padding = new Thickness(12), RowSpacing = 6 };
        var body = new StackPanel { Spacing = 5 };
        tile.Children.Add(body);
        TextBlock Label(string value, bool caption = false)
        {
            var label = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            if (caption) label.Style = (Style)Root.Resources["Caption"];
            body.Children.Add(label);
            return label;
        }
        var title = new Button { Style = (Style)Root.Resources["Tool"], HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, Content = new TextBlock { Text = g.Group.Name + "   ›",
            TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold } };
        ToolTipService.SetToolTip(title, g.Group.Name);
        title.Click += (_, _) => OpenGroup(index);
        body.Children.Add(title);
        var description = Label(g.Group.Description, true);
        var fields = g.Group.Fields.Take(4).ToArray();
        var values = fields.Select(f => Label(f.Name)).ToArray();
        var more = fields.Length == 0 ? Label("—") : null;
        if (g.Group.Fields.Length > 4) Label($"另有 {g.Group.Fields.Length - 4} 个字段，点击组名查看", true);
        var status = Label("", true);
        _paintGroup[g] = () =>
        {
            tile.BorderBrush = g == SelectedGroup ? AccentChip.Background : Workspace.BorderBrush;
            link.FontWeight = g == SelectedGroup ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            for (int i = 0; i < values.Length; i++)
            {
                var v = fields[i].Decode(g.Bytes);
                values[i].Text = $"{v.Name}     {v.Text} {v.Unit}" + (v.Status is "正常" or "待读取" ? "" : "   ·   " + v.Status);
                ToolTipService.SetToolTip(values[i], values[i].Text);
            }
            if (more != null) more.Text = g.Bytes == null ? "等待原始数据" : Packet.FormatHex(g.Bytes);
            description.Text = g.Group.Description + "   ·   " + PollStatus(g, index);
            status.Text = g.Failed ? $"失败 {g.Bad}  ·  {(g.Bytes == null ? "无数据" : "保留上次值")}" :
                g.LastGood == null ? "待读取" : $"{g.LastGood:HH:mm:ss.fff}   ·   {g.Elapsed} ms   ·   成功 {g.Good}   失败 {g.Bad}";
            ToolTipService.SetToolTip(status, g.State);
        };
        return tile;
    }
}
