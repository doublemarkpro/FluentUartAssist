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

    private string MarkDelta()
    {
        long samples = _timeMarks.Delta;
        double ms = _capture!.Ms(samples);
        string time = Math.Abs(ms) switch
        {
            > 0 and < .001 => $"{ms * 1e6:0.###} ns",
            >= .001 and < 1 => $"{ms * 1000:0.######} µs",
            _ => $"{ms:0.#########} ms"
        };
        return $"{_timeMarks.End} − {_timeMarks.Start} = {time}";
    }

    private void UpdateLogicMeasure()
    {
        int count = _timeMarks.Items.Length;
        LogicMeasureText.Text = count >= 2 ? MarkDelta() : count == 1 ? "标记 (1)" : "标记";
        string tip = count >= 2 ? $"{MarkDelta()}  ·  {_timeMarks.Delta:N0} 个采样点\n" : "";
        ToolTipService.SetToolTip(LogicMeasure, tip + "双击波形打标记，拖动编号微调。点击选择测量端点。");
        var visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (LogicFlags.Visibility != visibility)
        {
            LogicFlags.Visibility = visibility;
            LayoutLinked();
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
        _timeMarks = _timeMarks.Add(sample);
        UpdateLogicMeasure();
    }

    private void ShowLogicMarkers(object sender, RoutedEventArgs args)
    {
        if (_capture is not { } cap) return;
        CancelLogicClick();
        var panel = new StackPanel { Width = 318, Spacing = 10 };
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Bottom };
        var measure = new TextBlock { FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var detail = new TextBlock { FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap };
        Button ActionButton(string text, Action execute)
        {
            var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => execute();
            return button;
        }
        void Refresh()
        {
            measure.Text = _timeMarks.Items.Length >= 2 ? MarkDelta() : "时间标记";
            detail.Text = _timeMarks.Items.Length < 2 ? "在波形上双击打标记，拖动标记编号调整时间。" :
                $"相距 {Math.Abs(_timeMarks.Delta):N0} 个采样点  ·  {Math.Abs(cap.Ms(_timeMarks.Delta)):0.#########} ms";
            UpdateLogicMeasure();
        }
        void Build()
        {
            panel.Children.Clear();
            panel.Children.Add(measure);
            panel.Children.Add(detail);
            Refresh();
            var marks = _timeMarks.Items;
            if (marks.Length > 0)
            {
                string[] options = marks.Select(m => $"#{m.Id}    {cap.Ms(m.Sample):0.#########} ms").ToArray();
                void Endpoint(bool start)
                {
                    int id = start ? _timeMarks.Start : _timeMarks.End;
                    var combo = OptionsBox(start ? "起点" : "终点", options, Array.FindIndex(marks, m => m.Id == id));
                    combo.FontSize = 13;
                    combo.SelectionChanged += (_, _) =>
                    {
                        if (combo.SelectedIndex < 0 || _timeMarks.Items != marks) return;
                        id = marks[combo.SelectedIndex].Id;
                        _timeMarks = start ? _timeMarks with { Start = id } : _timeMarks with { End = id };
                        Refresh();
                    };
                    var locate = ActionButton("定位", () =>
                    {
                        flyout.Hide();
                        SetView(_timeMarks.Sample(id), _right - _left);
                    });
                    var delete = ActionButton("删除", () => { _timeMarks = _timeMarks.Remove(id); Build(); });
                    AutomationProperties.SetName(delete, start ? "删除起点标记" : "删除终点标记");
                    locate.VerticalAlignment = delete.VerticalAlignment = VerticalAlignment.Bottom;
                    var line = FormLine(combo, locate, delete);
                    line.ColumnDefinitions[1].Width = line.ColumnDefinitions[2].Width = GridLength.Auto;
                    panel.Children.Add(line);
                }
                Endpoint(true);
                if (marks.Length >= 2)
                {
                    Endpoint(false);
                    var zoom = ActionButton("放大两点之间", () =>
                    {
                        flyout.Hide();
                        SetView((_timeMarks.Sample(_timeMarks.Start) + _timeMarks.Sample(_timeMarks.End)) / 2.0,
                            Math.Abs(_timeMarks.Delta) * 1.25);
                    });
                    var use = ActionButton("设为 A/B 选区", () =>
                    {
                        long x = _timeMarks.Sample(_timeMarks.Start), y = _timeMarks.Sample(_timeMarks.End);
                        if (x == y) { detail.Text = "请选择时间不同的两个标记。"; return; }
                        flyout.Hide();
                        (_a, _b) = (Math.Min(x, y), Math.Max(x, y));
                        ShowBounds();
                    });
                    panel.Children.Add(FormLine(zoom, use));
                }
            }
            var clear = ActionButton("清空", () => { _timeMarks = TimeMarkers.Empty; Build(); });
            clear.IsEnabled = marks.Length > 0;
            panel.Children.Add(FormLine(ActionButton("标记 A", () => { AddTimeMark(_a); Build(); }),
                ActionButton("标记 B", () => { AddTimeMark(_b); Build(); }), clear));
        }
        Build();
        flyout.ShowAt(LogicMeasure);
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
            var brush = mark.Id == _timeMarks.End ? LogicBrush(3) : mark.Id == _timeMarks.Start ? LogicBrush(0) : ink;
            double x = LogicX(mark.Sample);
            double opacity = Selected(mark) ? .87 : .37;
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
            var badge = new Border { Background = brush, Opacity = Selected(mark) ? .18 : .09,
                Width = width, Height = 18, CornerRadius = new CornerRadius(4) };
            Shape(LogicFlags, badge, left, 0);
            Mark(LogicFlags, mark.Id.ToString(), left, 0, width, brush, true);
            ToolTipService.SetToolTip(LogicFlags.Children.Last(), $"#{mark.Id} · {_capture!.Ms(mark.Sample):0.#########} ms  拖动微调");
        }
    }
}
