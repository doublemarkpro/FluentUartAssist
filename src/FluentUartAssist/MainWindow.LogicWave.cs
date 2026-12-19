using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const double LaneHeight = 57;
    private double Axis => LogicPlot.ActualWidth < 650 ? 85 : 126;
    private double WaveWidth => Math.Max(1, LogicPlot.ActualWidth - Axis - 15);
    private int _dragLogic;
    private long _anchor;
    private uint _dragPointer;
    private Point _pressPoint;
    private readonly uint[] _lightWaves = [0x1466D2, 0x008366, 0xB76B08, 0x804FC4, 0xB34059, 0x047E99];
    private readonly uint[] _darkWaves = [0x71B8FF, 0x4BDFB4, 0xFFBB63, 0xC49BFF, 0xFF99B1, 0x63D6EF];

    private SolidColorBrush LogicBrush(int id)
    {
        var colors = Root.ActualTheme == ElementTheme.Dark ? _darkWaves : _lightWaves;
        uint rgb = colors[id % colors.Length];
        return new(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    private double LogicX(long sample) => Axis + (sample - _left) * WaveWidth / (_right - _left);

    private void SetView(double mid, double width)
    {
        if (_capture is not { } cap) return;
        long size = Math.Clamp((long)Math.Round(width), Math.Min(cap.Count, 16), cap.Count);
        _left = Math.Clamp((long)Math.Round(mid - size / 2.0), 0, cap.Count - size);
        _right = _left + size;
        ScheduleLogicDraw();
    }

    private void LogicZoomIn(object sender, RoutedEventArgs args) => SetView((_left + _right) / 2.0, (_right - _left) / 2.0);
    private void LogicZoomOut(object sender, RoutedEventArgs args) => SetView((_left + _right) / 2.0, (_right - _left) * 2);
    private void LogicPanLeft(object sender, RoutedEventArgs args) => SetView(_left, _right - _left);
    private void LogicPanRight(object sender, RoutedEventArgs args) => SetView(_right, _right - _left);
    private void LogicOverview(object sender, RoutedEventArgs args) => SetView(_capture!.Count / 2.0, _capture.Count);

    private void ShowBounds()
    {
        if (_capture is not { } cap) return;
        LogicStart.Text = cap.Ms(_a).ToString("0.#########");
        LogicEnd.Text = cap.Ms(_b).ToString("0.#########");
        LogicSpan.Text = $"Δ {cap.Ms(_b - _a):0.#########} ms";
        ToolTipService.SetToolTip(LogicSpan, $"{LogicSpan.Text} · {_b - _a:N0} 个采样点");
        ScheduleLogicDraw();
    }

    private bool ReadBounds()
    {
        if (_capture is not { } cap) return false;
        long Sample(TextBox input) => double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double ms) &&
            ms >= 0 && ms <= cap.Ms(cap.Count) + 1e-9 ? (long)Math.Round(ms * cap.Rate / 1000) : -1;
        long a = Sample(LogicStart), b = Sample(LogicEnd);
        if (a < 0 || b <= a || b > cap.Count)
        {
            Notify($"请输入毫秒时间，0 ≤ A < B ≤ {cap.Ms(cap.Count):0.#########}。");
            return false;
        }
        _a = a; _b = b;
        ShowBounds();
        return true;
    }

    private void ZoomLogicSelection(object sender, RoutedEventArgs args)
    {
        if (ReadBounds()) SetView((_a + _b) / 2.0, (_b - _a) * 1.10);
    }

    private void DecodeSelection(object sender, RoutedEventArgs args)
    {
        if (!ReadBounds()) return;
        _rangeStart = _a; _rangeEnd = _b;
        SetView((_a + _b) / 2.0, (_b - _a) * 1.10);
        ListLogic();
    }

    private void DecodeAll(object sender, RoutedEventArgs args)
    {
        _a = _rangeStart = 0; _b = _rangeEnd = _capture!.Count;
        ShowBounds();
        ListLogic();
        LogicOverview(sender, args);
    }

    private void InitLogicPointer()
    {
        foreach (var surface in new[] { LogicPlot, LogicRuler, LogicMap })
        {
            surface.PointerPressed += LogicPressed;
            surface.PointerMoved += LogicMoved;
            surface.PointerReleased += (sender, e) =>
            {
                if (_dragLogic == 0 || _dragPointer != e.Pointer.PointerId) return;
                var up = e.GetCurrentPoint(surface).Position;
                bool pick = _dragLogic == 3 && surface == LogicPlot && Math.Abs(up.X - _pressPoint.X) < 2 && Math.Abs(up.Y - _pressPoint.Y) < 3;
                surface.ReleasePointerCapture(e.Pointer);
                _dragLogic = 0;
                if (pick)
                {
                    int pin = _visiblePins.Order().Skip((int)(_pressPoint.Y / LaneHeight)).FirstOrDefault(-1);
                    int index = Array.FindIndex(_listed, f => f.Channel == pin && f.Start <= _anchor && f.End > _anchor);
                    if (index < 0) return;
                    if (LogicList.SelectedIndex == index) LocateLogicFrame();
                    else LogicList.SelectedIndex = index;
                    LogicList.ScrollIntoView(LogicList.SelectedItem);
                }
            };
            surface.PointerCaptureLost += (_, _) => _dragLogic = 0;
            surface.PointerWheelChanged += (_, e) =>
            {
                if (_capture == null || surface == LogicPlot && !e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control)) return;
                var point = e.GetCurrentPoint(surface);
                double frac = Math.Clamp((point.Position.X - Axis) / WaveWidth, 0, 1);
                long span = _right - _left;
                double width = Math.Clamp(span * (point.Properties.MouseWheelDelta > 0 ? .6 : 1.7), Math.Min(16, _capture.Count), _capture.Count);
                SetView(_left + span * frac + width * (.5 - frac), width);
                e.Handled = true;
            };
        }
        ToolTipService.SetToolTip(LogicRuler, "拖动选择时间段，滚轮缩放。波形区用 Ctrl + 滚轮缩放。");
        foreach (var input in new[] { LogicStart, LogicEnd })
            input.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) ReadBounds(); };
    }

    private long PickSample(double x) => _left + (long)Math.Round((_right - _left) * Math.Clamp((x - Axis) / WaveWidth, 0, 1));

    private void LogicPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_capture == null || _dragLogic != 0) return;
        var surface = (Canvas)sender;
        var point = e.GetCurrentPoint(surface);
        double x = point.Position.X;
        if (x < Axis || !point.Properties.IsLeftButtonPressed || !surface.CapturePointer(e.Pointer)) return;
        _dragPointer = e.Pointer.PointerId;
        _pressPoint = point.Position;
        _anchor = PickSample(x);
        double da = Math.Abs(x - LogicX(_a)), db = Math.Abs(x - LogicX(_b));
        _dragLogic = surface == LogicMap ? 4 : Math.Min(da, db) > 11 ? 3 : da < db ? 1 : 2;
        if (_dragLogic == 4) LogicMoved(sender, e);
        e.Handled = true;
    }

    private void LogicMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_capture is not { } cap || _dragLogic == 0 || _dragPointer != e.Pointer.PointerId) return;
        double x = e.GetCurrentPoint((Canvas)sender).Position.X;
        if (_dragLogic == 3 && Math.Abs(x - _pressPoint.X) < 2) return;
        long time = PickSample(x);
        if (_dragLogic == 4) SetView((x - Axis) * cap.Count / WaveWidth, _right - _left);
        else if (_dragLogic == 1) _a = Math.Min(time, _b - 1);
        else if (_dragLogic == 2) _b = Math.Max(time, _a + 1);
        else if (time != _anchor) { _a = Math.Min(_anchor, time); _b = Math.Max(_anchor, time); }
        if (_dragLogic != 4) ShowBounds();
        e.Handled = true;
    }

    private void ResizeLogicPlot(object sender, SizeChangedEventArgs args) => ScheduleLogicDraw();

    private void ScheduleLogicDraw()
    {
        if (_capture == null || _logicDrawPending || _closed || LogicLayout.Visibility != Visibility.Visible) return;
        _logicDrawPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _logicDrawPending = false;
            if (!_closed && LogicLayout.Visibility == Visibility.Visible && _capture != null) DrawLogic(_capture);
        });
    }

    private static void Shape(Canvas area, FrameworkElement child, double x, double y)
    {
        Canvas.SetLeft(child, x); Canvas.SetTop(child, y);
        area.Children.Add(child);
    }

    private static void Band(Canvas area, Brush ink, double x, double y, double width, double height, double opacity)
    {
        if (width <= 0 || height <= 0) return;
        Shape(area, new Rectangle { Fill = ink, Width = width, Height = height, Opacity = opacity, IsHitTestVisible = false }, x, y);
    }

    private static void Mark(Canvas area, string text, double x, double y, double width, Brush? ink = null, bool center = false)
    {
        var item = new TextBlock { Text = text, FontSize = 12, FontFamily = new FontFamily("Consolas,Microsoft YaHei UI"),
            Width = Math.Max(1, width), TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = center ? TextAlignment.Center : TextAlignment.Left };
        if (ink != null) item.Foreground = ink;
        ToolTipService.SetToolTip(item, text);
        Shape(area, item, x, y);
    }

    private void DrawLogic(LogicCapture cap)
    {
        var map = LogicMap;
        var ruler = LogicRuler;
        var plot = LogicPlot;
        plot.Height = LaneHeight * _visiblePins.Count;
        if (plot.ActualWidth < 180) return;
        plot.Children.Clear(); ruler.Children.Clear(); map.Children.Clear();
        var ink = new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray);
        var blue = LogicBrush(0);
        var violet = LogicBrush(3);
        double right = Axis + WaveWidth;
        Mark(map, "全程", 10, 4, Axis - 14, ink);
        Mark(ruler, "时间 / ms", 10, 5, Axis - 14, ink);
        int bins = Math.Max(1, (int)WaveWidth / 3);
        var density = new double[bins];
        foreach (int pin in _visiblePins)
        {
            var ch = cap.Channel(pin);
            for (int j = 0; j < bins; j++)
            {
                int count = ch.After((j + 1) * cap.Count / bins) - ch.After(j * cap.Count / bins);
                density[j] += count;
            }
        }
        var activity = new Polyline { Stroke = blue, StrokeThickness = 2, Opacity = .55 };
        for (int i = 0; i < bins; i++)
        {
            if (density[i] == 0) continue;
            double x = Axis + i * WaveWidth / bins;
            activity.Points.Add(new Point(x, 21));
            activity.Points.Add(new Point(x, Math.Max(4, 18 - Math.Log2(density[i]))));
            activity.Points.Add(new Point(x, 21));
        }
        map.Children.Add(activity);
        double l = Axis + _left * WaveWidth / cap.Count, r = Axis + _right * WaveWidth / cap.Count;
        Band(map, blue, l, 1, r - l, 23, .14);
        Band(map, blue, l, 1, 2, 23, .95); Band(map, blue, r - 1, 1, 2, 23, .95);
        double first = LogicX(_a), last = LogicX(_b);
        Band(plot, blue, Math.Max(Axis, first), 0, Math.Min(right, last) - Math.Max(Axis, first), plot.Height, .06);
        double perTick = cap.Ms(_right - _left) * 90 / WaveWidth;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(perTick)));
        double step = magnitude * new[] { 1, 2, 5, 10 }.FirstOrDefault(k => magnitude * k >= perTick, 10);
        double startMs = cap.Ms(_left);
        for (double tick = Math.Ceiling(startMs / step) * step; tick <= cap.Ms(_right); tick += step)
        {
            double x = Axis + (tick - startMs) * WaveWidth / cap.Ms(_right - _left);
            Band(plot, ink, x, 0, 1, plot.Height, .16);
            Band(ruler, ink, x, 21, 1, 5, .55);
            if (Math.Abs(x - first) < 57 || Math.Abs(x - last) < 57 || x < Axis + 50 || x > right - 50) continue;
            Mark(ruler, tick.ToString("0.#########"), x - 45, 2, 90, ink, true);
        }
        int index = 0;
        foreach (int pin in _visiblePins.Order())
        {
            var ch = cap.Channel(pin);
            var tone = LogicBrush(pin);
            double y = index++ * LaneHeight;
            Band(plot, ink, 0, y, right, 1, .16);
            Mark(plot, "D" + pin, 10, y + 9, Axis - 12, tone);
            string name = ch.Name == pin.ToString() || ch.Name == "" ?
                _byPin.TryGetValue(pin, out var group) ? group[0].Bus : "数字" : ch.Name;
            Mark(plot, name, 10, y + 28, Axis - 12, ink);
            if (SelectedLogic is { } f && f.Channel == pin)
            {
                double from = Math.Max(Axis, LogicX(f.Start));
                Band(plot, tone, from, y + 1, Math.Min(right, LogicX(f.End)) - from, LaneHeight - 2, .16);
            }
            DrawSignal(ch, y, tone);
            DrawByteLabels(pin, y, tone);
        }
        foreach (var (x, label, color) in new[] { (first, "A", blue), (last, "B", violet) })
        {
            if (x < Axis || x > right) continue;
            Band(plot, color, x, 0, 1.5, plot.Height, .95);
            Band(ruler, color, x, 19, 1.5, 7, .95);
            double flag = Math.Clamp(x - (label == "A" ? 20 : 0), Axis - 19, right - 4);
            Band(ruler, color, flag, 1, 20, 20, .18);
            Mark(ruler, label, flag, 2, 20, color, true);
        }
    }

    private void DrawSignal(LogicChannel ch, double top, Brush color)
    {
        var wave = new Polyline { Stroke = color, StrokeThickness = 1.45, IsHitTestVisible = false };
        var pts = wave.Points;
        bool level = ch.High(_left);
        double Y(bool high) => top + (high ? 9 : 32);
        pts.Add(new Point(Axis, Y(level)));
        int stop = ch.After(_right);
        // Coalesce transitions mapping to the same pixel while preserving narrow pulses.
        for (int i = ch.After(_left); i < stop;)
        {
            double x = LogicX(ch.Edges[i]);
            int next = i + 1;
            if (next < stop && LogicX(ch.Edges[next]) < x + 1)
                next = Math.Min(stop, ch.After(ch.Edges[i] + (long)((_right - _left) / WaveWidth)));
            pts.Add(new Point(x, Y(level)));
            pts.Add(new Point(x, Y(!level)));
            if ((next - i) % 2 == 0) pts.Add(new Point(x, Y(level)));
            else level = !level;
            i = next;
        }
        pts.Add(new Point(Axis + WaveWidth, Y(level)));
        LogicPlot.Children.Add(wave);
    }

    private void DrawByteLabels(int pin, double top, Brush color)
    {
        if (!_byPin.TryGetValue(pin, out var frames)) return;
        int lo = 0, hi = frames.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (frames[mid].End <= _left) lo = mid + 1; else hi = mid;
        }
        double limit = Axis + WaveWidth, previous = Axis;
        for (int i = lo; i < frames.Length && frames[i].Start < _right; i++)
        {
            var f = frames[i];
            double start = LogicX(f.Start), end = LogicX(f.End);
            if (end - start < 18) continue;
            void Tag(double a, double b, string label, bool error)
            {
                a = Math.Max(a, previous); b = Math.Min(b, limit);
                if (b - a < 17) return;
                var brush = error ? LogicBrush(4) : color;
                Band(LogicPlot, brush, a, top + 36, b - a - 1, 18, .11);
                Mark(LogicPlot, label, a, top + 36, b - a, brush, true);
                previous = b;
            }
            if ((end - start) / f.Symbols.Length < 18)
                Tag(start, end, $"{f.Symbols.Length} B", f.Error != null);
            else foreach (var b in f.Symbols)
            {
                if (b.Start >= _right) break;
                if (b.End > _left) Tag(LogicX(b.Start), LogicX(b.End), b.Value.ToString("X2"), b.Error != null);
            }
        }
    }
}
