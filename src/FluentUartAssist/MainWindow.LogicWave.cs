using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const double LaneHeight = 57;
    private double Axis => LogicPlot.ActualWidth < 650 ? 85 : 126;
    private double WaveWidth => Math.Max(1, LogicPlot.ActualWidth - Axis - 15);
    private enum LogicDrag { None, A, B, Select, Map, Pan, Zoom, Channel }
    private LogicDrag _dragLogic;
    private long _panLeft;
    private ulong _lastClick;
    private Point _lastPoint;
    private int _snapPin;
    private LogicViewport CurrentView => new(_left, _right);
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
        (_left, _right) = LogicViewport.Fit(cap.Count, mid, width);
        ViewToPower();
        ScheduleLogicDraw();
    }

    private void LogicZoomIn(object sender, RoutedEventArgs args) => SetView((_left + _right) / 2.0, (_right - _left) / 2.0);
    private void LogicZoomOut(object sender, RoutedEventArgs args) => SetView((_left + _right) / 2.0, (_right - _left) * 2);
    private void LogicPanLeft(object sender, RoutedEventArgs args) => SetView(_left, _right - _left);
    private void LogicPanRight(object sender, RoutedEventArgs args) => SetView(_right, _right - _left);
    private void LogicOverview(object sender, RoutedEventArgs args) => SetView(_capture!.Count / 2.0, _capture.Count);

    private void ShowBounds(bool sync = true)
    {
        if (_capture is not { } cap) return;
        LogicStart.Text = cap.Ms(_a).ToString("0.#########");
        LogicEnd.Text = cap.Ms(_b).ToString("0.#########");
        LogicSpan.Text = $"Δ {cap.Ms(_b - _a):0.#########} ms";
        ToolTipService.SetToolTip(LogicSpan, $"{LogicSpan.Text} · {_b - _a:N0} 个采样点");
        if (sync) MarkersToPower();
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
        LogicScroll.ViewChanged += (_, _) => ScheduleLogicDraw();
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(CancelChannelKey), true);
        LogicPlot.PointerCanceled += (_, e) => { if (e.Pointer.PointerId == _dragPointer) EndChannelMove(false); };
        LogicPlot.Unloaded += (_, _) => EndChannelMove(false);
        foreach (var surface in new[] { LogicPlot, LogicRuler, LogicMap, LinkedChart })
        {
            surface.PointerPressed += LogicPressed;
            surface.PointerMoved += LogicMoved;
            surface.PointerReleased += LogicReleased;
            surface.PointerCaptureLost += (_, e) =>
            {
                if (e.Pointer.PointerId != _dragPointer) return;
                if (_dragLogic == LogicDrag.Channel) EndChannelMove(false);
                else _dragLogic = LogicDrag.None;
            };
            surface.PointerWheelChanged += (_, e) =>
            {
                if (_capture is not { } cap || _dragLogic != LogicDrag.None) return;
                var point = e.GetCurrentPoint(surface);
                if (point.Position.X < Axis || point.Properties.IsHorizontalMouseWheel) return;
                double frac = Math.Clamp((point.Position.X - Axis) / WaveWidth, 0, 1);
                var target = CurrentView.Zoom(cap.Count, frac, point.Properties.MouseWheelDelta);
                if (surface == LogicMap) SetView(cap.Count * frac, target.Width);
                else
                {
                    (_left, _right) = target;
                    ViewToPower();
                    ScheduleLogicDraw();
                }
                e.Handled = true;
            };
        }
        ToolTipService.SetToolTip(LogicRuler, "拖动标尺选择 A/B。波形区滚轮缩放，左拖平移，右拖放大，双击全览。");
        foreach (var input in new[] { LogicStart, LogicEnd })
            input.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) ReadBounds(); };
    }

    private long PickSample(double x) => _left + (long)Math.Round((_right - _left) * Math.Clamp((x - Axis) / WaveWidth, 0, 1));

    private long CursorSample(double x)
    {
        long sample = PickSample(x);
        if (_capture is not { } cap || LogicSnap.IsChecked != true || IsDown(Windows.System.VirtualKey.Menu)) return sample;
        if (_snapPin == -2 && _timeline is { } axis)
        {
            if (axis.Marker(sample) is int i && axis.Cursor(i) is long snapped &&
                Math.Abs(snapped - sample) <= 6 * (_right - _left) / WaveWidth) return snapped;
            return sample;
        }
        return CurrentView.Snap(sample, 6 * (_right - _left) / WaveWidth,
            _snapPin < 0 ? cap.Channels.Where(c => _visiblePins.Contains(c.Id)) : new[] { cap.Channel(_snapPin) });
    }

    private void LogicPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_capture == null || _dragLogic != LogicDrag.None) return;
        var surface = (Canvas)sender;
        var point = e.GetCurrentPoint(surface);
        double x = point.Position.X;
        if (surface == LogicPlot && x < Axis && point.Properties.IsLeftButtonPressed)
        {
            int index = (int)Math.Floor(point.Position.Y / LaneHeight);
            if (_visiblePins.Count < 2 || index < 0 || index >= _visiblePins.Count || !surface.CapturePointer(e.Pointer)) return;
            _dragPointer = e.Pointer.PointerId;
            BeginChannelMove(index, e.GetCurrentPoint(LogicScroll).Position.Y);
            e.Handled = true;
            return;
        }
        bool zoom = point.Properties.IsRightButtonPressed && surface != LogicMap;
        if (x < Axis || !(point.Properties.IsLeftButtonPressed || zoom) || !surface.CapturePointer(e.Pointer)) return;
        _dragPointer = e.Pointer.PointerId;
        _pressPoint = point.Position;
        _panLeft = _left;
        _snapPin = surface == LogicPlot ? VisibleLogicPins.Skip((int)(point.Position.Y / LaneHeight)).FirstOrDefault(-1) :
            surface == LinkedChart ? -2 : -1;
        double da = Math.Abs(x - LogicX(_a)), db = Math.Abs(x - LogicX(_b));
        _dragLogic = surface == LogicMap ? LogicDrag.Map : zoom ? LogicDrag.Zoom :
            Math.Min(da, db) <= 8 ? da < db ? LogicDrag.A : LogicDrag.B :
            surface == LogicRuler ? LogicDrag.Select : LogicDrag.Pan;
        _anchor = _dragLogic is LogicDrag.Select or LogicDrag.Zoom ? CursorSample(x) : PickSample(x);
        if (_dragLogic == LogicDrag.Map) LogicMoved(sender, e);
        e.Handled = true;
    }

    private void LogicReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragLogic == LogicDrag.None || _dragPointer != e.Pointer.PointerId) return;
        if (_dragLogic == LogicDrag.Channel)
        {
            var at = e.GetCurrentPoint(LogicScroll).Position;
            MoveChannel(at.Y);
            EndChannelMove(at.X >= 0 && at.X <= LogicScroll.ActualWidth && at.Y >= 0 && at.Y <= LogicScroll.ActualHeight);
            e.Handled = true;
            return;
        }
        var surface = (Canvas)sender;
        var point = e.GetCurrentPoint(surface);
        var action = _dragLogic;
        bool click = Math.Abs(point.Position.X - _pressPoint.X) < 3 && Math.Abs(point.Position.Y - _pressPoint.Y) < 4;
        if (!click) LogicMoved(sender, e);
        _dragLogic = LogicDrag.None;
        surface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (action == LogicDrag.Zoom && !click && Math.Abs(point.Position.X - _pressPoint.X) >= 3 &&
            CursorSample(point.Position.X) != _anchor)
        {
            SetView((_a + _b) / 2d, (_b - _a) * 1.1);
            return;
        }
        if (!click || surface != LogicPlot && surface != LinkedChart) return;
        if (surface == LinkedChart && action == LogicDrag.Zoom)
        {
            _b = Math.Max(_a + 1, CursorSample(point.Position.X));
            ShowBounds();
            return;
        }
        if (action == LogicDrag.Zoom) return;
        if (_lastClick != 0 && point.Timestamp - _lastClick < 450000 &&
            Math.Abs(point.Position.X - _lastPoint.X) < 5 && Math.Abs(point.Position.Y - _lastPoint.Y) < 5)
        {
            _lastClick = 0;
            LogicOverview(sender, new());
            return;
        }
        _lastClick = point.Timestamp;
        _lastPoint = point.Position;
        if (surface == LinkedChart)
        {
            if (action == LogicDrag.Pan)
            {
                _a = Math.Min(_b - 1, CursorSample(point.Position.X));
                ShowBounds();
            }
            return;
        }
        int index = Array.FindIndex(_listed, f => f.Channel == _snapPin && f.Start <= _anchor && f.End > _anchor);
        if (index >= 0) JumpLogic(index);
    }

    private void LogicMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_capture is not { } cap || _dragLogic == LogicDrag.None || _dragPointer != e.Pointer.PointerId) return;
        if (_dragLogic == LogicDrag.Channel)
        {
            MoveChannel(e.GetCurrentPoint(LogicScroll).Position.Y);
            e.Handled = true;
            return;
        }
        double x = e.GetCurrentPoint((Canvas)sender).Position.X;
        double dx = x - _pressPoint.X;
        e.Handled = true;
        if (_dragLogic == LogicDrag.Map) { SetView((x - Axis) * cap.Count / WaveWidth, _right - _left); return; }
        if (_dragLogic == LogicDrag.Pan)
        {
            SetView(_panLeft + (.5 - dx / WaveWidth) * (_right - _left), _right - _left);
            return;
        }
        long sample = CursorSample(x);
        if (_dragLogic == LogicDrag.A) _a = Math.Min(sample, _b - 1);
        else if (_dragLogic == LogicDrag.B) _b = Math.Max(sample, _a + 1);
        else if (sample != _anchor && Math.Abs(dx) >= 2) { _a = Math.Min(_anchor, sample); _b = Math.Max(_anchor, sample); }
        ShowBounds();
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

    private static bool Mark(Canvas area, string text, double x, double y, double width, Brush? ink = null,
        bool center = false, bool requireFit = false)
    {
        var item = new TextBlock { Text = text, FontSize = 12, FontFamily = new FontFamily("Consolas,Microsoft YaHei UI"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = center ? TextAlignment.Center : TextAlignment.Left };
        if (requireFit)
        {
            item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (item.DesiredSize.Width + 6 > width) return false;
        }
        item.Width = Math.Max(1, width);
        if (ink != null) item.Foreground = ink;
        ToolTipService.SetToolTip(item, text);
        Shape(area, item, x, y);
        return true;
    }

    private int _mapBins;
    private ulong _mapPins;
    private LogicCapture? _mapSource;
    private readonly Polyline _activity = new() { StrokeThickness = 2, Opacity = .55, IsHitTestVisible = false };

    private void DrawOverview(LogicCapture cap, Brush brush)
    {
        int bins = Math.Max(1, (int)WaveWidth / 3);
        ulong mask = 0;
        foreach (int pin in _visiblePins) mask |= 1UL << pin;
        if (_mapBins != bins || _mapPins != mask || !ReferenceEquals(_mapSource, cap))
        {
            _mapBins = bins;
            _mapPins = mask;
            _mapSource = cap;
            var density = new int[bins];
            foreach (int pin in _visiblePins)
            {
                var ch = cap.Channel(pin);
                int last = 0;
                for (int j = 0; j < bins; j++)
                {
                    int next = ch.After((j + 1) * cap.Count / bins);
                    density[j] += next - last;
                    last = next;
                }
            }
            _activity.Points.Clear();
            for (int i = 0; i < bins; i++)
            {
                if (density[i] == 0) continue;
                double x = Axis + i * WaveWidth / bins;
                _activity.Points.Add(new Point(x, 21));
                _activity.Points.Add(new Point(x, Math.Max(4, 18 - Math.Log2(density[i]))));
                _activity.Points.Add(new Point(x, 21));
            }
        }
        _activity.Stroke = brush;
        LogicMap.Children.Add(_activity);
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
        if (_timeline != null) DrawLinked(ink, right);
        Mark(map, "全程", 10, 4, Axis - 14, ink);
        Mark(ruler, Axis < 100 ? "毫秒" : "时间 / ms", 10, 5, Axis - 20, ink);
        DrawOverview(cap, blue);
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
        foreach (var previous in _logicLanes.Values) previous.Children.Clear();
        _logicLanes.Clear();
        int index = -1, row = 0;
        foreach (int pin in VisibleLogicPins)
        {
            var ch = cap.Channel(pin);
            var tone = LogicBrush(pin);
            double y = ++index * LaneHeight;
            if (index != _channelMove?.From && (y + 2 * LaneHeight < LogicScroll.VerticalOffset ||
                y > LogicScroll.VerticalOffset + LogicScroll.ActualHeight + LaneHeight)) continue;
            var lane = new Canvas { Width = right, Height = LaneHeight };
            _logicLanes.Add(index, lane);
            Shape(plot, lane, 0, y);
            Band(lane, ink, 0, 0, right, 1, .16);
            Mark(lane, "D" + pin, 10, 9, Axis - 36, tone);
            string name = ch.Name == pin.ToString() || ch.Name == "" ?
                _byPin.TryGetValue(pin, out var group) ? group[0].Bus : "数字" : ch.Name;
            Mark(lane, name, 10, 28, Axis - 12, ink);
            if (_visiblePins.Count > 1) AddChannelGrip(lane, ch.Label);
            double labelStart = 0, labelEnd = 0;
            if (SelectedLogic is { } f && f.Channel == pin)
            {
                double from = Math.Max(Axis, LogicX(f.Start));
                Band(lane, tone, from, 1, Math.Min(right, LogicX(f.End)) - from, LaneHeight - 2, .16);
                if (_highlightField is { } field)
                {
                    double x = Math.Max(Axis, LogicX(field.Start)), end = Math.Min(right, LogicX(field.End));
                    Band(lane, violet, x, 1, end - x, LaneHeight - 2, .24);
                    string text = field.Value.Name + " = " + field.Value.Text + field.Value.Unit;
                    if (end - x > 17 && Mark(lane, text, x, 36, end - x, ink, true, requireFit: true))
                    {
                        labelStart = x;
                        labelEnd = end;
                    }
                }
            }
            DrawSignal(lane, ch, tone.Color, row++);
            DrawByteLabels(lane, pin, tone, labelStart, labelEnd);
        }
        if (_channelMove is { Active: true } drag) ArrangeChannelMove(drag);
        if (_waveRows.Count > row) _waveRows.RemoveRange(row, _waveRows.Count - row);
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

    private readonly List<Image> _waveRows = [];
    private uint[] _wavePixels = [];

    private void DrawSignal(Canvas lane, LogicChannel ch, Color color, int row)
    {
        // Paint at the monitor's native resolution. No line joins, miter spikes
        // or fractional pen widths when multiple edges land on the same pixel.
        double scale = Root.XamlRoot.RasterizationScale;
        int stroke = Math.Max(1, (int)Math.Round(1.4 * scale));
        int x = (int)Math.Round(Axis * scale);
        int y = (int)Math.Round(9 * scale) - stroke / 2;
        int width = Math.Max(1, (int)Math.Round((Axis + WaveWidth) * scale) - x);
        int height = (int)Math.Round(23 * scale) + stroke;
        if (_waveRows.Count == row) _waveRows.Add(new Image { Stretch = Stretch.Fill, IsHitTestVisible = false });
        var image = _waveRows[row];
        if (image.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            image.Source = bitmap = new WriteableBitmap(width, height);
        if (_wavePixels.Length < width * height) _wavePixels = new uint[width * height];
        var pixels = _wavePixels.AsSpan(0, width * height);
        uint bgra = 0xFF000000u | (uint)color.R << 16 | (uint)color.G << 8 | color.B;
        CurrentView.DrawSignal(ch, pixels, width, stroke, bgra);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(MemoryMarshal.AsBytes(pixels));
        bitmap.Invalidate();
        image.Width = width / scale;
        image.Height = height / scale;
        Shape(lane, image, x / scale, y / scale);
    }

    private void DrawByteLabels(Canvas lane, int pin, Brush color, double labelStart, double labelEnd)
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
                if (b - a < 17 || a < labelEnd && b > labelStart) return;
                var brush = error ? LogicBrush(4) : color;
                Band(lane, brush, a, 36, b - a - 1, 18, .11);
                Mark(lane, label, a, 36, b - a, brush, true);
                previous = b;
            }
            var format = LogicText.Resolve(f);
            double minimum = format switch { LogicRadix.Binary => 60, LogicRadix.Octal or LogicRadix.Decimal => 24, _ => 18 };
            if ((end - start) / f.Symbols.Length < minimum)
            {
                string title = f.Status != "正常" ? f.Status : format == LogicRadix.Auto || f.Category is "ASCII" or "AT" ? LogicText.Render(f, 48) :
                    f.Meaning != "" ? f.Meaning : f.Category;
                Tag(start, end, title == "" ? $"{f.Symbols.Length} B" : title, f.Status != "正常");
            }
            else if (format == LogicRadix.Auto && f.Uart is { } text)
            {
                foreach (var (offset, length, rune) in text.Characters())
                {
                    var first = f.Symbols[offset];
                    if (first.Start >= _right) break;
                    var last = f.Symbols[offset + length - 1];
                    if (last.End <= _left) continue;
                    string label = rune.IsAscii ? LogicText.Symbol((byte)rune.Value, format) : rune.ToString();
                    Tag(LogicX(first.Start), LogicX(last.End), label, f.Status != "正常");
                }
            }
            else foreach (var b in f.Symbols)
            {
                if (b.Start >= _right) break;
                if (b.End > _left) Tag(LogicX(b.Start), LogicX(b.End), LogicText.Symbol(b.Value, format), b.Error != null || f.Status != "正常");
            }
        }
    }
}
