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

    private Border MarkChip(int id, bool current = false)
    {
        var brush = MarkBrush(id);
        var color = brush.Color;
        color.A = 40;
        return new Border
        {
            MinWidth = 25, Height = 24, Padding = new Thickness(4, 0, 4, 0), CornerRadius = new CornerRadius(5),
            BorderBrush = brush, BorderThickness = new Thickness(current ? 2 : 0),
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

    private Button EndpointButton(MarkerDistance pair, bool end)
    {
        int id = end ? pair.End : pair.Start;
        string role = end ? "终点" : "起点";
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Content = MarkChip(id),
            Padding = new Thickness(2), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(button, $"更换{role}标记 {id}");
        ToolTipService.SetToolTip(button, $"更换{role}标记");
        button.Click += (_, _) => PickEndpoint(button, pair, end);
        return button;
    }

    private void PickEndpoint(Button anchor, MarkerDistance pair, bool end)
    {
        if (_capture is not { } cap || AnalysisBusy || _dragLogic != LogicDrag.None) return;
        var before = _timeMarks;
        var groups = before.Groups;
        int index = Array.IndexOf(groups, pair);
        if (index < 0) return;
        ShowMarkerPicker(anchor, before, pair, end, true, candidate =>
        {
            if (_closed || _capture != cap || before != _timeMarks || AnalysisBusy) return;
            ChangeMarkers(before.SetDistance(candidate, index));
            UpdateLogicMeasure();
        });
    }

    private void ShowMarkerPicker(Button anchor, TimeMarkers marks, MarkerDistance pair, bool end,
        bool preventDuplicates, Action<MarkerDistance> choose)
    {
        int current = end ? pair.End : pair.Start;
        int opposite = end ? pair.Start : pair.End;
        var groups = marks.Groups;
        int digits = marks.Items.Max(m => m.Id).ToString().Length;
        int columns = Math.Min(marks.Items.Length, Math.Min(marks.Items.Length <= 8 ? 4 : 6, 264 / (24 + 8 * digits)));
        int rows = (marks.Items.Length + columns - 1) / columns;
        var grid = new Grid { RowSpacing = 2, ColumnSpacing = 2 };
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var scroll = new ScrollViewer { Content = grid, MaxHeight = Math.Clamp(LogicLayout.ActualHeight - 200, 112, 266) };
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        var flyout = new Flyout { Content = scroll, FlyoutPresenterStyle = style, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        AutomationProperties.SetName(scroll, end ? "选择终点" : "选择起点");
        for (int i = 0; i < marks.Items.Length; i++)
        {
            int id = marks.Items[i].Id;
            var candidate = marks.ReplaceEndpoint(pair, end, id);
            bool duplicate = preventDuplicates && candidate != pair && groups.Contains(candidate);
            string suffix = duplicate ? "这组测量已存在" : id == opposite ? "对调起点和终点" : id == current ? "当前" : "";
            var item = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Content = MarkChip(id, id == current),
                Padding = new Thickness(3), MinWidth = 32, IsEnabled = !duplicate, Opacity = duplicate ? .4 : 1
            };
            AutomationProperties.SetName(item, $"标记 {id} {suffix}");
            if (suffix != "") ToolTipService.SetToolTip(item, suffix);
            if (id == current) flyout.Opened += (_, _) => item.StartBringIntoView();
            item.Click += (_, _) =>
            {
                flyout.Hide();
                if (candidate != pair) choose(candidate);
            };
            Grid.SetRow(item, i / columns);
            Grid.SetColumn(item, i % columns);
            grid.Children.Add(item);
        }
        flyout.ShowAt(anchor);
    }

    private TextBlock MeasureRow(StackPanel rows, StackPanel chips, string hint, Action open, Action remove, Action? zoom = null)
    {
        var value = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = new FontFamily("Consolas,Microsoft YaHei UI"), FontSize = 12 };
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(4, 4, 1, 4)
        };
        button.Click += (_, _) => open();
        ToolTipService.SetToolTip(button, hint);
        var delete = MeasureTool("\uE711", zoom == null ? "删除标记及关联测量" : "仅移除本组测量", remove);
        if (zoom == null)
        {
            var target = FormLine(chips, value);
            target.ColumnDefinitions[0].Width = GridLength.Auto;
            button.Content = target;
        }
        else button.Content = value;
        var row = zoom == null ? FormLine(button, delete) : FormLine(chips, button, MeasureTool("\uE71F", "放大两点之间", zoom), delete);
        row.ColumnSpacing = 1;
        for (int i = 0; i < row.ColumnDefinitions.Count; i++)
            if (i != (zoom == null ? 0 : 1)) row.ColumnDefinitions[i].Width = GridLength.Auto;
        rows.Children.Add(row);
        return value;
    }

    private void RefreshMeasurements(int moved)
    {
        foreach (var (pair, value) in _distanceValues)
        {
            if (moved != 0 && pair.Start != moved && pair.End != moved) continue;
            value.Text = MarkDelta(pair);
            ToolTipService.SetToolTip(value, $"{pair.End} − {pair.Start} = {value.Text}");
        }
        foreach (var mark in _timeMarks.Items)
        {
            if (moved != 0 && moved != mark.Id) continue;
            var value = _markValues[mark.Id];
            value.Text = $"{_capture!.Ms(mark.Sample):0.#########} ms";
            ToolTipService.SetToolTip(value, $"{value.Text}  ·  点击定位");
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
            var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                Children = { EndpointButton(pair, true), new TextBlock { Text = "−", VerticalAlignment = VerticalAlignment.Center }, EndpointButton(pair, false) } };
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
        MarkerDistance pair = editing ?? new(marks[0].Id, marks[^1].Id);
        var start = new Button();
        var end = new Button();
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        var endpoints = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { start, end } };
        var box = new StackPanel { Spacing = 12, MinWidth = 290, Children = { endpoints, preview } };
        var dialog = Dialog(index < 0 ? "添加时间距离" : "编辑时间距离", box, index < 0 ? "添加" : "保存");
        dialog.SecondaryButtonText = "解析区间";
        StackPanel Label(string role, int id) => new() { Orientation = Orientation.Horizontal, Spacing = 8, Children =
        {
            new TextBlock { Text = role, VerticalAlignment = VerticalAlignment.Center }, MarkChip(id),
            new FontIcon { Glyph = "\uE70D", FontSize = 11 }
        } };
        void ShowPair(MarkerDistance selection)
        {
            pair = selection;
            start.Content = Label("起点", pair.Start);
            end.Content = Label("终点", pair.End);
            int match = Array.IndexOf(groups, pair);
            long samples = Math.Abs(before.Difference(pair));
            bool duplicate = match >= 0 && match != index;
            dialog.IsPrimaryButtonEnabled = !duplicate && pair.Start != pair.End;
            dialog.IsSecondaryButtonEnabled = samples > 0;
            preview.Text = pair.Start == pair.End ? "请选择两个不同的标记。" :
                $"{pair.End} − {pair.Start} = {MarkDelta(pair)}" + (duplicate ? "\n这组测量已存在。" : "");
        }
        start.Click += (_, _) => ShowMarkerPicker(start, before, pair, false, false, ShowPair);
        end.Click += (_, _) => ShowMarkerPicker(end, before, pair, true, false, ShowPair);
        ShowPair(pair);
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
        var (scale, origin, columns, stroke) = SignalPixels();
        var view = CurrentView;
        double Project(long sample) => view.MarkerCenter(sample, columns, stroke) / scale;
        foreach (var flag in LogicFlag.Arrange(_timeMarks, _left, _right, columns / scale, _dragMark, Project))
        {
            int id = flag.Id;
            var brush = MarkBrush(id);
            double x = origin / scale + flag.X;
            bool selected = id == _timeMarks.Start || id == _timeMarks.End;
            double opacity = id == _dragMark ? 1 : selected ? .85 : .54;
            // All segments share the same stroke center, including the linked trace.
            void Segment(Canvas canvas, double startX, double top, double bottom, double alpha)
            {
                if (bottom <= top) return;
                var line = new Line { X1 = startX, Y1 = top, X2 = x, Y2 = bottom,
                    Stroke = brush, StrokeThickness = 1, Opacity = alpha, IsHitTestVisible = false };
                Canvas.SetZIndex(line, 2);
                Shape(canvas, line, 0, 0);
            }
            Segment(LogicPlot, x, 0, LogicPlot.Height, opacity);
            if (_timeline != null) Segment(LinkedChart, x, 0, LinkedChart.ActualHeight, opacity);
            double width = flag.Width, left = origin / scale + flag.Left;
            if (width == 0) { Segment(LogicFlags, x, 16, 23, .7); continue; }
            _flagHits.Add((id, left, left + width));
            Segment(LogicFlags, left + width / 2, 18, 23, 1);
            var badge = new Border { Background = brush, Opacity = selected ? .23 : .15,
                Width = width, Height = 18, CornerRadius = new CornerRadius(4) };
            Shape(LogicFlags, badge, left, 0);
            Mark(LogicFlags, id.ToString(), left, 0, width, brush, true);
            ToolTipService.SetToolTip(LogicFlags.Children.Last(), $"#{id} · {_capture!.Ms(_timeMarks.Sample(id)):0.#########} ms  拖动微调");
        }
    }
}
