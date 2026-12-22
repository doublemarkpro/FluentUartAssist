using System.Globalization;
using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.Text;
using Field = FluentUartAssist.Core.Field;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _plotTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Field _first = new("TEMP", "°C"), _second = new("HUM", "%RH");
    private Sampler? _sampler;
    private Sample[] _snapshot = [];
    private Sample[] _points = [];
    private long _missedBlocks;
    private int _selected = -1, _oversized;
    private bool _onPlot, _frozen, _sampling;
    private bool IsDemo => PlotSource.SelectedIndex == 1;

    private bool _serialPlot;

    private void OpenSerial(object sender, RoutedEventArgs args) => ShowSerial(_serialPlot);
    private void OpenTerminal(object sender, RoutedEventArgs args) => ShowSerial(false);
    private void OpenPlot(object sender, RoutedEventArgs args) => ShowSerial(true);

    private void ShowSerial(bool plot)
    {
        if (plot && FocusFloating(PlotLayout))
        {
            NavPlot.IsChecked = false;
            return;
        }
        if (FocusFloating(SerialWorkspace)) NavTerminal.IsChecked = false;
        else
        {
            // A returning serial workspace is already visible, even while another page still owns the header.
            if (NavTerminal.IsChecked != true || !InMain(SerialWorkspace)) HideWorkspaces();
            NavTerminal.IsChecked = true;
            Heading.Text = "串口终端";
            SerialWorkspace.Visibility = Visibility.Visible;
        }
        SetSerialView(plot);
    }

    private void SetSerialView(bool plot)
    {
        bool wasReading = TerminalLayout.Visibility == Visibility.Visible;
        _serialPlot = plot;
        NavLog.IsChecked = !plot;
        NavPlot.IsChecked = plot;
        TerminalLayout.Visibility = ShowFlash(!plot && SerialWorkspace.Visibility == Visibility.Visible);
        bool floating = _floating.ContainsKey(PlotLayout);
        _onPlot = floating || (plot && SerialWorkspace.Visibility == Visibility.Visible);
        PlotLayout.Visibility = ShowFlash(_onPlot);
        SyncRail();
        if (_onPlot)
        {
            _plotTimer.Start();
            if (_sampler == null) ResetPlot();
            else RefreshPlot();
        }
        else _plotTimer.Stop();
        if (!wasReading && TerminalLayout.Visibility == Visibility.Visible)
        {
            _scrolling = false;
            FlushTerminal();
            if (Following) ScrollToLatest();
        }
    }

    private void ResetPlot()
    {
        _sampler = IsDemo ? new Sampler(new("TEMP", "°C"), new("HUM", "%RH"), Charset.Utf8)
            : new Sampler(_first, _second, RxEncoding);
        _frozen = false;
        _selected = -1;
        _missedBlocks = 0;
        _oversized = 0;
        _snapshot = [];
        PlotPause.Content = "暂停";
        PlotPause.IsEnabled = !IsDemo;
        if (IsDemo)
        {
            var initial = DateTime.Today.AddHours(12);
            for (int i = 0; i < 240; i++)
            {
                double t = 24.6 + .6 * Math.Sin(i * .07) + .1 * Math.Cos(i * .2);
                double h = 52.3 + 1.6 * Math.Cos(i * .06) + .3 * Math.Sin(i * .26);
                string raw = FormattableString.Invariant($"TEMP={t:F2},HUM={h:F2}\r\n");
                _sampler.Push(new(i + 1, initial.AddSeconds(i), Direction.RX, Encoding.UTF8.GetBytes(raw), 0));
            }
            _snapshot = _sampler.Snapshot();
        }
        RebuildChart();
        RefreshPlot();
    }

    private async void RefreshPlot()
    {
        if (_closed || !_onPlot || _sampling || _sampler is not { } parser || IsDemo) return;
        _sampling = true;
        try
        {
            await Task.Run(() => parser.Replay(_vm.Log));
            if (_closed || _sampler != parser) return;
            if (!_frozen && (parser.Count != (_snapshot.LastOrDefault()?.Index ?? 0)
                || _oversized != parser.Oversized || _missedBlocks != parser.MissedBlocks))
            {
                _missedBlocks = parser.MissedBlocks;
                _oversized = parser.Oversized;
                _snapshot = parser.Snapshot();
                RebuildChart();
            }
        }
        catch (Exception ex) { _plotTimer.Stop(); Notify("解析采样数据失败。" + ex.Message); }
        finally { _sampling = false; }
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs args) { if (_ready && _onPlot) ResetPlot(); }
    private void RangeChanged(object sender, SelectionChangedEventArgs args) { if (_ready && _onPlot) { _selected = -1; RebuildChart(); } }
    private void PlotResized(object sender, SizeChangedEventArgs args) { if (_onPlot) DrawPlot(); }
    private void StopFromPlot(object sender, RoutedEventArgs args) => _job?.Cancel();

    private void FreezePlot(object sender, RoutedEventArgs args)
    {
        _frozen = !_frozen;
        PlotPause.Content = _frozen ? "继续" : "暂停";
        if (!_frozen) TrackLatest(sender, args);
        else DrawPlot();
    }

    private void TrackLatest(object sender, RoutedEventArgs args)
    {
        _selected = -1;
        _frozen = false;
        PlotPause.Content = "暂停";
        RefreshPlot();
        DrawPlot();
    }

    private async void EditFields(object sender, RoutedEventArgs args)
    {
        var a = new TextBox { Header = "左轴字段", Text = _first.Key, MaxLength = 32, Width = 184 };
        var b = new TextBox { Header = "右轴字段", Text = _second.Key, MaxLength = 32, Width = 184 };
        var ua = new TextBox { Header = "单位", Text = _first.Unit, MaxLength = 12, Width = 108 };
        var ub = new TextBox { Header = "单位", Text = _second.Unit, MaxLength = 12, Width = 108 };
        var form = new StackPanel { Spacing = 12, Children =
        {
            new TextBlock { Text = "按名称提取 TEMP=24.6,HUM=52.3，或用 #1、#2 读取逗号、分号或制表符分隔的列。应用后回到串口数据。", TextWrapping = TextWrapping.Wrap, Width = 320 },
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { a, ua } },
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { b, ub } }
        }};
        if (await Dialog("字段设置", form, "应用").ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var first = new Field(a.Text.Trim(), ua.Text.Trim());
            var second = new Field(b.Text.Trim(), ub.Text.Trim());
            _ = new Sampler(first, second, RxEncoding);
            _first = first;
            _second = second;
            if (IsDemo) PlotSource.SelectedIndex = 0; else ResetPlot();
        }
        catch (ArgumentException ex) { Notify(ex.Message); }
    }

    private async void ExportSamples(object sender, RoutedEventArgs args)
    {
        var rows = _snapshot;
        if (rows.Length == 0 || _sampler is not { } sampler) return;
        try
        {
            var path = await PickSave(IsDemo ? "UART-demo" : LogFileName("samples"), ".csv", "采样数据");
            if (path == null) return;
            await Task.Run(() => File.WriteAllText(path, sampler.Csv(rows), new UTF8Encoding(true)));
            Notify($"已导出 {rows.Length:N0} 条采样记录。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("导出采样失败。" + ex.Message); }
    }

    private void CurveToggle(object sender, RoutedEventArgs args)
    {
        if (CurveA.IsChecked != true && CurveB.IsChecked != true) ((CheckBox)sender).IsChecked = true;
        DrawPlot();
    }

    private void RebuildChart()
    {
        int n = PlotRange.SelectedIndex switch { 0 => 50, 2 => 1000, _ => 200 };
        _points = _snapshot.Length > n ? _snapshot[^n..] : _snapshot;
        if (_selected >= _points.Length) _selected = -1;
        DrawPlot();
    }

    private const double PlotInset = 76;

    private void SelectPoint(object sender, TappedRoutedEventArgs args)
    {
        if (_points.Length == 0 || Chart.ActualWidth <= 2 * PlotInset) return;
        double f = (args.GetPosition(Chart).X - PlotInset) / (Chart.ActualWidth - 2 * PlotInset);
        _selected = (int)Math.Round(Math.Clamp(f, 0, 1) * (_points.Length - 1));
        if (!IsDemo) { _frozen = true; PlotPause.Content = "继续"; }
        DrawPlot();
    }

    private static string Value(double? value) => value?.ToString("G6", CultureInfo.InvariantCulture) ?? "—";

    private void DrawPlot()
    {
        if (!_onPlot || _sampler is not { } sampler) return;
        var chosen = _points.Length == 0 ? null : _points[_selected >= 0 ? _selected : ^1];
        CurveA.Content = $"左轴  {sampler.First.Label}    {Value(chosen?.A)}";
        CurveB.Content = $"右轴  {sampler.Second.Label}    {Value(chosen?.B)}";
        SampleTime.Text = chosen == null ? "" : $"#{chosen.Index}    {chosen.Time:HH:mm:ss.fff}    " +
            (IsDemo ? "示例" : $"会话 {chosen.Session} · RX #{chosen.FirstId}–{chosen.LastId}");
        SampleValue.Text = chosen == null ? "按 CR / LF 或 250 ms 空闲间隔分行" :
            $"{sampler.First.Key} = {Value(chosen.A)} {sampler.First.Unit}       {sampler.Second.Key} = {Value(chosen.B)} {sampler.Second.Unit}";
        SampleRaw.Text = chosen?.Raw ?? "发送 TEMP=24.6,HUM=52.3 测试，或在上方选择示例回放。";
        Latest.IsEnabled = _selected >= 0 || _frozen;
        PlotExport.IsEnabled = _snapshot.Length > 0;
        PlotStatus.Text = (IsDemo ? "示例数据" : _frozen ? "显示已暂停" : "串口数据") +
            $"   ·   按采样序号显示 {_points.Length} 点   ·   可导出 {_snapshot.Length:N0} 条   ·   点击曲线查看原文" +
            (_missedBlocks > 0 ? $"   ·   未回放 {_missedBlocks:N0} 条" : "") +
            (_oversized > 0 ? $"   ·   跳过 {_oversized} 个超长行" : "");
        Chart.Children.Clear();
        bool hasData = _points.Any(s => CurveA.IsChecked == true && s.A.HasValue || CurveB.IsChecked == true && s.B.HasValue);
        NoPoints.Visibility = hasData ? Visibility.Collapsed : Visibility.Visible;
        NoPointsHint.Text = _points.Length == 0 ? "等待接收数据" : "当前记录没有匹配值，请检查字段设置";
        double w = Chart.ActualWidth, h = Chart.ActualHeight;
        if (w < 240 || h < 70 || !hasData) return;
        double X(int index) => PlotInset + (w - 2 * PlotInset) * index / Math.Max(1, _points.Length - 1);
        double bottom = h - 26, height = bottom - 12;
        var ink = PlotStatus.Foreground;
        void Line(double x1, double y1, double x2, double y2, double opacity) =>
            Chart.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = ink, StrokeThickness = 1, Opacity = opacity });
        void Label(string text, double left, double top, Brush color, TextAlignment align = TextAlignment.Center)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Width = PlotInset - 6, TextAlignment = align, Foreground = color, TextTrimming = TextTrimming.CharacterEllipsis };
            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, top);
            Chart.Children.Add(label);
        }
        int ticks = h < 90 ? 1 : h < 170 ? 2 : 4;
        for (int i = 0; i <= ticks; i++)
        {
            double y = bottom - i * height / ticks;
            Line(PlotInset, y, w - PlotInset, y, 0.21);
        }
        int steps = Math.Min(_points.Length - 1, Math.Max(1, (int)((w - 2 * PlotInset) / 110)));
        for (int i = 0; i <= steps; i++)
        {
            int index = (int)Math.Round(i * (_points.Length - 1.0) / Math.Max(steps, 1));
            Label($"#{_points[index].Index}", X(index) - (PlotInset - 6) / 2, h - 19, ink);
        }
        if (_selected >= 0) Line(X(_selected), 8, X(_selected), bottom, .8);
        if (CurveA.IsChecked == true) Series(s => s.A, CurveA.Foreground, false);
        if (CurveB.IsChecked == true) Series(s => s.B, CurveB.Foreground, true);

        void Series(Func<Sample, double?> get, Brush color, bool right)
        {
            var values = _points.Select(get).OfType<double>().ToArray();
            if (values.Length == 0) return;
            double min = values.Min(), max = values.Max();
            double margin = min == max ? Math.Max(1, Math.Abs(min) * .05) : (max - min) * .1;
            min -= margin;
            max += margin;
            if (max <= min) return;
            for (int j = 0; j <= ticks; j++)
                Label((min + j * (max - min) / ticks).ToString("G4", CultureInfo.InvariantCulture),
                      right ? w - PlotInset + 6 : 0, bottom - j * height / ticks - 8, color,
                      right ? TextAlignment.Left : TextAlignment.Right);
            var geometry = new PathGeometry();
            PathFigure? figure = null;
            PolyLineSegment? segment = null;
            for (int i = 0; i < _points.Length; i++)
            {
                if (get(_points[i]) is not double v) { figure = null; continue; }
                var p = new Point(X(i), bottom - (v - min) / (max - min) * height);
                if (figure == null || i > 0 && _points[i].Session != _points[i - 1].Session)
                {
                    figure = new PathFigure { StartPoint = p, IsFilled = false };
                    segment = new PolyLineSegment();
                    figure.Segments.Add(segment);
                    geometry.Figures.Add(figure);
                    segment.Points.Add(new Point(p.X + .2, p.Y));
                }
                else segment!.Points.Add(p);
                if (_points[i] == chosen || _points.Length < 20)
                {
                    var dot = new Ellipse { Width = 7, Height = 7, Fill = color };
                    Canvas.SetLeft(dot, p.X - 3.5);
                    Canvas.SetTop(dot, p.Y - 3.5);
                    Chart.Children.Add(dot);
                }
            }
            Chart.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = geometry, Stroke = color, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round,
                StrokeEndLineCap = PenLineCap.Round, StrokeStartLineCap = PenLineCap.Round
            });
        }
    }
}
