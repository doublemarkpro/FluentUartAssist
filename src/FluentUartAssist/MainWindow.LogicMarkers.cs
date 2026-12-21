using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private TimeMarkers _timeMarks = TimeMarkers.Empty;
    private readonly List<(int Id, double Left, double Right)> _flagHits = [];
    private int _dragMark;

    private readonly Dictionary<MarkerDistance, TextBlock> _distanceValues = [];
    private readonly Dictionary<int, TextBlock> _markValues = [];

    private SolidColorBrush MarkBrush(int id) => LogicBrush(((id - 1) % 6) switch
    {
        0 => 1, 1 => 0, 2 => 3, 3 => 2, 4 => 4, _ => 5
    });

    private string MarkDelta(MarkerDistance pair)
    {
        double ms = _capture!.Ms(_timeMarks.Difference(pair));
        return Math.Abs(ms) switch
        {
            > 0 and < .001 => $"{ms * 1e6:0.###} ns",
            >= .001 and < 1 => $"{ms * 1000:0.######} µs",
            _ => $"{ms:0.#########} ms"
        };
    }

    private void UpdateLogicMeasure(int moved = 0)
    {
        UndoMarks.IsEnabled = _markerHistory.CanUndo;
        if (moved == 0) TimeSurface.ShowMarkerCursor(false);
        var visibility = _timeMarks.Items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (LogicFlags.Visibility != visibility)
        {
            LogicFlags.Visibility = visibility;
            LayoutLinked();
        }
        if (MeasurePane.Visibility == Visibility.Visible)
        {
            if (moved == 0) BuildMeasureRows();
            else RefreshMeasurements(moved);
        }
        ScheduleLogicDraw();
    }

    private void AddTimeMark(long sample)
    {
        if (_timeMarks.Items.Length >= TimeMarkers.Limit || _timeMarks.NextId >= int.MaxValue - 1)
        {
            Notify("标记已满，请先删除部分标记。");
            return;
        }
        ChangeMarkers(_timeMarks.Add(sample));
        FollowLogicCursor(sample);
        UpdateLogicMeasure();
    }

    private void ClearTimeMarks(object sender, RoutedEventArgs args)
    {
        ChangeMarkers(TimeMarkers.Empty);
        UpdateLogicMeasure();
    }

    private Border MarkChip(int id)
    {
        var brush = MarkBrush(id);
        var color = brush.Color;
        color.A = 40;
        return new Border
        {
            MinWidth = 25, Height = 24, Padding = new Thickness(4, 0, 4, 0), CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(color),
            Child = new TextBlock { Text = id.ToString(), FontSize = 13, Foreground = brush, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center }
        };
    }

    private Button MeasureTool(string glyph, string help, Action run)
    {
        var button = new Button { Style = (Style)Root.Resources["LogTool"], Content = new FontIcon { Glyph = glyph, FontSize = 13 } };
        AutomationProperties.SetName(button, help);
        ToolTipService.SetToolTip(button, help);
        button.Click += (_, _) => run();
        return button;
    }

    private TextBlock MeasureRow(StackPanel rows, StackPanel chips, string hint, Action open, Action remove, Action? zoom = null)
    {
        var value = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = new FontFamily("Consolas,Microsoft YaHei UI"), FontSize = 12 };
        var content = FormLine(chips, value);
        content.ColumnDefinitions[0].Width = GridLength.Auto;
        content.ColumnSpacing = 7;
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(4, 4, 1, 4)
        };
        button.Click += (_, _) => open();
        ToolTipService.SetToolTip(button, hint);
        var delete = MeasureTool("\uE711", zoom == null ? "删除标记及关联测量" : "仅移除本组测量", remove);
        var row = zoom == null ? FormLine(button, delete) : FormLine(button, MeasureTool("\uE71F", "放大两点之间", zoom), delete);
        row.ColumnSpacing = 1;
        for (int i = 1; i < row.ColumnDefinitions.Count; i++) row.ColumnDefinitions[i].Width = GridLength.Auto;
        rows.Children.Add(row);
        return value;
    }

    private void RefreshMeasurements(int moved)
    {
        foreach (var (pair, value) in _distanceValues)
        {
            if (moved != 0 && pair.Start != moved && pair.End != moved) continue;
            long samples = Math.Abs(_timeMarks.Difference(pair));
            value.Text = $"{MarkDelta(pair)}\n{samples:N0} 点";
            ToolTipService.SetToolTip(value, $"{pair.End} − {pair.Start} = {MarkDelta(pair)}  ·  {samples:N0} 个采样点");
        }
        foreach (var mark in _timeMarks.Items)
        {
            if (moved != 0 && moved != mark.Id) continue;
            var value = _markValues[mark.Id];
            value.Text = $"{_capture!.Ms(mark.Sample):0.#########} ms";
            ToolTipService.SetToolTip(value, $"{value.Text}  ·  采样点 {mark.Sample:N0}  ·  点击定位");
        }
    }

    private void BuildMeasureRows()
    {
        _distanceValues.Clear();
        _markValues.Clear();
        DistanceRows.Children.Clear();
        MarkRows.Children.Clear();
        var groups = _timeMarks.Groups;
        DistanceTitle.Text = $"时间距离 ({groups.Length})";
        MarkTitle.Text = $"标记 ({_timeMarks.Items.Length})";
        AddDistance.IsEnabled = _timeMarks.Items.Length > 1 && groups.Length < TimeMarkers.Limit;
        ClearMarks.IsEnabled = _timeMarks.Items.Length > 0;
        if (groups.Length == 0)
            DistanceRows.Children.Add(new TextBlock { Text = _timeMarks.Items.Length < 2 ?
                "双击波形放置两个标记即可测时。" : "点击「添加」选择要比较的两个标记。",
                FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 12) });
        foreach (var pair in groups)
        {
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3,
                Children = { MarkChip(pair.End), new TextBlock { Text = "−", VerticalAlignment = VerticalAlignment.Center }, MarkChip(pair.Start) } };
            _distanceValues[pair] = MeasureRow(DistanceRows, chips, "编辑测量端点或解析区间",
                () => EditDistance(pair),
                () => { ChangeMarkers(_timeMarks.RemoveDistance(pair)); UpdateLogicMeasure(); },
                () =>
                {
                    CloseLogicOverlay();
                    var x = _timeMarks.Sample(pair.Start);
                    var y = _timeMarks.Sample(pair.End);
                    SetView((x + y) / 2d, Math.Abs(y - x) * 1.25);
                });
        }
        foreach (var mark in _timeMarks.Items)
        {
            var chips = new StackPanel { Children = { MarkChip(mark.Id) } };
            _markValues[mark.Id] = MeasureRow(MarkRows, chips, "定位标记",
                () => { CloseLogicOverlay(); SetView(_timeMarks.Sample(mark.Id), _right - _left); FollowLogicCursor(_timeMarks.Sample(mark.Id)); },
                () => { ChangeMarkers(_timeMarks.Remove(mark.Id)); UpdateLogicMeasure(); });
        }
        RefreshMeasurements(0);
    }

    private void NewDistance(object sender, RoutedEventArgs e) => EditDistance(null);

    private async void EditDistance(MarkerDistance? editing)
    {
        if (_capture is not { } cap || _timeMarks.Items.Length < 2 || AnalysisBusy) return;
        var before = _timeMarks;
        var marks = before.Items;
        var groups = before.Groups;
        int index = editing is { } old ? Array.IndexOf(groups, old) : -1;
        var values = marks.Select(m => $"#{m.Id}    {cap.Ms(m.Sample):0.#########} ms").ToArray();
        var start = OptionsBox("起点", values, editing == null ? 0 : Array.FindIndex(marks, m => m.Id == editing.Value.Start));
        var end = OptionsBox("终点", values, editing == null ? marks.Length - 1 : Array.FindIndex(marks, m => m.Id == editing.Value.End));
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        var box = new StackPanel { Spacing = 12, MinWidth = 290, Children = { start, end, preview } };
        var dialog = Dialog(index < 0 ? "添加时间距离" : "编辑时间距离", box, index < 0 ? "添加" : "保存");
        dialog.SecondaryButtonText = "解析区间";
        MarkerDistance pair = default;
        void ShowPair()
        {
            if (start.SelectedIndex < 0 || end.SelectedIndex < 0) return;
            pair = new(marks[start.SelectedIndex].Id, marks[end.SelectedIndex].Id);
            int match = Array.IndexOf(groups, pair);
            long samples = Math.Abs(before.Difference(pair));
            bool duplicate = match >= 0 && match != index;
            dialog.IsPrimaryButtonEnabled = !duplicate && pair.Start != pair.End;
            dialog.IsSecondaryButtonEnabled = samples > 0;
            preview.Text = pair.Start == pair.End ? "请选择两个不同的标记。" :
                $"{pair.End} − {pair.Start} = {MarkDelta(pair)}  ·  {samples:N0} 点" + (duplicate ? "\n这组测量已存在。" : "");
        }
        start.SelectionChanged += (_, _) => ShowPair();
        end.SelectionChanged += (_, _) => ShowPair();
        ShowPair();
        var result = await dialog.ShowAsync();
        if (_closed || before != _timeMarks || !ReferenceEquals(_capture, cap)) return;
        if (result == ContentDialogResult.Primary)
        {
            ChangeMarkers(before.SetDistance(pair, index));
            UpdateLogicMeasure();
        }
        else if (result == ContentDialogResult.Secondary)
        {
            long x = before.Sample(pair.Start), y = before.Sample(pair.End);
            (_a, _b) = (Math.Min(x, y), Math.Max(x, y));
            ShowBounds();
            DecodeSelection(this, new());
        }
    }

    private void DrawTimeMarks(Brush ink)
    {
        _flagHits.Clear();
        if (_timeMarks.Items.Length == 0) return;
        Mark(LogicFlags, $"标记 ({_timeMarks.Items.Length})", 10, 1, Axis - 12, ink);
        bool Selected(TimeMark m) => m.Id == _timeMarks.Start || m.Id == _timeMarks.End;
        var visible = _timeMarks.Items.Where(m => m.Sample >= _left && m.Sample <= _right)
            .OrderByDescending(m => m.Id == _dragMark).ThenByDescending(Selected).ThenBy(m => m.Sample);
        foreach (var mark in visible)
        {
            var brush = MarkBrush(mark.Id);
            double x = LogicX(mark.Sample);
            double opacity = Selected(mark) ? .85 : .54;
            Band(LogicPlot, brush, x, 0, 1, LogicPlot.Height, opacity);
            if (_timeline != null) Band(LinkedChart, brush, x, 0, 1, LinkedChart.ActualHeight, opacity);
            double width = Math.Max(24, 10 + mark.Id.ToString().Length * 8);
            double left = Math.Clamp(x - width / 2, Axis, Axis + WaveWidth - width);
            bool Occupied(double a) => _flagHits.Any(h => h.Left < a + width + 2 && h.Right + 2 > a);
            if (Occupied(left))
            {
                double after = _flagHits.Where(h => h.Left < left + width + 2 && h.Right + 2 > left).Max(h => h.Right) + 3;
                double before = _flagHits.Where(h => h.Left < left + width + 2 && h.Right + 2 > left).Min(h => h.Left) - width - 3;
                if (after + width <= Axis + WaveWidth && !Occupied(after)) left = after;
                else if (before >= Axis && !Occupied(before)) left = before;
                else { Band(LogicFlags, brush, x, 16, 1, 7, .7); continue; }
            }
            _flagHits.Add((mark.Id, left, left + width));
            Shape(LogicFlags, new Line { X1 = left + width / 2, Y1 = 18, X2 = x, Y2 = 23,
                Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false }, 0, 0);
            var badge = new Border { Background = brush, Opacity = Selected(mark) ? .23 : .15,
                Width = width, Height = 18, CornerRadius = new CornerRadius(4) };
            Shape(LogicFlags, badge, left, 0);
            Mark(LogicFlags, mark.Id.ToString(), left, 0, width, brush, true);
            ToolTipService.SetToolTip(LogicFlags.Children.Last(), $"#{mark.Id} · {_capture!.Ms(mark.Sample):0.#########} ms  拖动微调");
        }
    }
}
