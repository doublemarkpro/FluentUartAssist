using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private PollCsv? _csv;
    private Task _csvDrain = Task.CompletedTask;

    private async void RemoveGroup()
    {
        int index = BusGroup.SelectedIndex;
        var confirm = Dialog("删除读取组", $"将删除「{SelectedGroup.Group.Name}」和本组的字段。", "删除");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closed || _busCancel != null) return;
        _groups.RemoveAt(index);
        SelectGroup(Math.Min(index, _groups.Count - 1));
        SaveTemplate();
        RenderBus();
    }

    private async void ToggleCsv(object sender, RoutedEventArgs args)
    {
        if (_csv != null) { await CloseCsv(); return; }
        CsvToggle.IsEnabled = false;
        try
        {
            if (await PickSave($"Modbus-{DateTime.Now:yyyyMMdd-HHmmss}", ".csv", "CSV 数据") is not string path ||
                _closed || _exiting) return;
            _csv = new(path);
            CsvToggle.Content = "停止记录";
            UpdateBus();
            ToolTipService.SetToolTip(CsvToggle, path);
        }
        catch (Exception ex) { if (!_closed) Notify("无法记录 CSV。" + ex.Message); }
        finally { if (!_closed) CsvToggle.IsEnabled = true; }
    }

    private Task CloseCsv()
    {
        if (_csv == null) return _csvDrain;
        var csv = _csv;
        _csv = null;
        return _csvDrain = FinishCsv(csv);
    }

    private async Task FinishCsv(PollCsv csv)
    {
        CsvToggle.IsEnabled = false;
        try { await csv.DisposeAsync(); }
        catch (Exception ex) { if (!_closed) Notify("CSV 记录未完整保存。" + ex.Message); }
        finally
        {
            if (!_closed)
            {
                CsvToggle.Content = "记录 CSV";
                UpdateBus();
                ToolTipService.SetToolTip(CsvToggle, "记录所有组的后续读取结果");
                CsvToggle.IsEnabled = true;
            }
        }
    }

    private void RefreshAlarms()
    {
        int total = _groups.Sum(g => g.Monitor.Alarms);
        AlarmTab.Text = total == 0 ? "报警" : $"报警 {total}";
        if (BusViews.SelectedItem != AlarmTab) return;
        string[] events = _groups.SelectMany(g => g.Monitor.Events.Select(line => $"{line}   ·   {g.Group.Name}"))
            .OrderDescending().Take(200).ToArray();
        AlarmView.ItemsSource = events.Length > 0 ? events : new[] { "尚无报警，编辑字段可设置上下限。" };
    }

    private void RenderMonitor(GroupState g)
    {
        TrendView.Visibility = BusViews.SelectedItem == TrendTab ? Visibility.Visible : Visibility.Collapsed;
        AlarmView.Visibility = BusViews.SelectedItem == AlarmTab ? Visibility.Visible : Visibility.Collapsed;
        RefreshAlarms();
        if (TrendView.Visibility != Visibility.Visible) return;
        var names = g.Group.Fields.Where(f => !f.Textual).Select(f => f.Name).ToArray();
        if (TraceField.ItemsSource is not string[] old || !old.SequenceEqual(names))
        {
            TraceField.ItemsSource = names;
            int index = Array.IndexOf(names, "湿度");
            TraceField.SelectedIndex = index >= 0 ? index : names.Length == 0 ? -1 : 0;
        }
        DrawTrace();
    }

    private void TraceSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_busReady) DrawTrace();
    }

    private void DrawTrace()
    {
        TraceCanvas.Children.Clear();
        TraceValue.Text = TraceRange.Text = "";
        if (TraceField.SelectedItem is not string field) { TraceRange.Text = "请先添加数值字段。"; return; }
        var g = SelectedGroup;
        DrawSeries(g.Monitor.Trend(field), g.Group.Fields.First(f => f.Name == field).Unit, TraceCanvas, TraceRange, TraceValue);
    }

    private void DrawSeries(TrendPoint[] values, string unit, Canvas TraceCanvas, TextBlock TraceRange, TextBlock TraceValue)
    {
        if (values.Length == 0) { TraceRange.Text = "等待读取数据…"; return; }
        var latest = values[^1];
        TraceValue.Text = $"{latest.Value:G8} {unit}    ·    {values.Length} 个采样点";
        double lo = values.Min(p => p.Value), hi = values.Max(p => p.Value);
        TraceRange.Text = $"{values[0].Time:HH:mm:ss} – {latest.Time:HH:mm:ss}   ·   最小 {lo:G6}   ·   最大 {hi:G6}   ·   最近 600 点";
        double w = TraceCanvas.ActualWidth, h = TraceCanvas.ActualHeight;
        const double gutter = 90;
        if (w <= gutter + 4 || h < 8) return;
        // A short protocol preview may only have room for the two end labels.
        double pad = Math.Min(h / 2, Math.Max(10, h * 0.07));
        double Y(double fraction) => pad + (h - 2 * pad) * fraction;
        int intervals = hi == lo ? 0 : Math.Min(4, (int)((h - 2 * pad) / 21));
        for (int i = 0; h >= 20 && i <= intervals; i++)
        {
            double ratio = intervals == 0 ? 0.5 : (double)i / intervals;
            double y = Y(ratio);
            TraceCanvas.Children.Add(new Line { X1 = gutter, X2 = w - 4, Y1 = y, Y2 = y, Stroke = TraceValue.Foreground, Opacity = 0.14 });
            var label = new TextBlock { Text = (hi * (1 - ratio) + lo * ratio).ToString("G5"),
                Width = gutter - 8, TextAlignment = TextAlignment.Right, Opacity = 0.75, FontSize = 12 };
            Canvas.SetTop(label, y - 9);
            TraceCanvas.Children.Add(label);
        }
        var line = new Polyline { Stroke = RxMark.Foreground, StrokeThickness = 2 };
        double range = hi - lo;
        double duration = (latest.Time - values[0].Time).TotalMilliseconds;
        for (int i = 0; i < values.Length; i++)
        {
            double ratio = duration > 0 ? Math.Clamp((values[i].Time - values[0].Time).TotalMilliseconds / duration, 0, 1)
                : (double)i / Math.Max(1, values.Length - 1);
            double y = range > 0 && double.IsFinite(range) ? (values[i].Value - lo) / range : 0.5;
            line.Points.Add(new Point(gutter + (w - gutter - 4) * ratio, Y(1 - y)));
        }
        TraceCanvas.Children.Add(line);
        var dot = new Ellipse { Width = 7, Height = 7, Fill = line.Stroke };
        var end = line.Points[line.Points.Count - 1];
        Canvas.SetLeft(dot, end.X - 3.5);
        Canvas.SetTop(dot, end.Y - 3.5);
        TraceCanvas.Children.Add(dot);
    }
}
