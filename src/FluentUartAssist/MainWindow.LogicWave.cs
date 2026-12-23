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
    private double Axis => LogicPlot.ActualWidth < 650 ? 85 : 126;
    private double WaveWidth => Math.Max(1, LogicPlot.ActualWidth - Axis - 15);
    private enum LogicDrag { None, Select, Map, Pan, Zoom, Channel, Height, Flag }
    private LogicDrag _dragLogic;
    private long _panLeft;
    private double _drawnLogicTop;
    private readonly record struct WaveTap(Point Point, ulong Timestamp)
    {
        public bool Matches(Point point, ulong timestamp) => Timestamp != 0 && timestamp - Timestamp < 450000 &&
            Math.Abs(point.X - Point.X) < 5 && Math.Abs(point.Y - Point.Y) < 5;
    }
    private WaveTap _lastClick;
    private Canvas? _tapSurface;
    private int _tapLabel;
    private readonly DispatcherTimer _frameTap = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private LogicFrame? _pendingFrame;
    private int _snapPin;
    private LogicViewport CurrentView => new(_left, _right);
    private long _anchor;
    private uint _dragPointer;
    private Point _pressPoint;
    private bool _timeDragging;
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
        CancelLogicClick();
        (_left, _right) = LogicViewport.Fit(cap.Count, mid, width);
        ViewToPower();
        ScheduleLogicDraw();
    }

    private void LogicZoomIn(object sender, RoutedEventArgs args) => SetView((_left + _right) / 2.0, (_right - _left) / 2.0);
    private void LogicZoomOut(object sender, RoutedEventArgs args) => SetView((_left + _right) / 2.0, (_right - _left) * 2);
    private void LogicPanLeft(object sender, RoutedEventArgs args) => SetView(_left, _right - _left);
    private void LogicPanRight(object sender, RoutedEventArgs args) => SetView(_right, _right - _left);
    private void LogicOverview(object sender, RoutedEventArgs args) => SetView(_capture!.Count / 2.0, _capture.Count);

    private bool HasLogicSelection => _capture != null && (_a > 0 || _b < _capture.Count);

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
            Notify($"请输入毫秒时间，0 ≤ 起点 < 终点 ≤ {cap.Ms(cap.Count):0.#########}。");
            return false;
        }
        _a = a; _b = b;
        ShowBounds();
        return true;
    }

    private void ZoomLogicSelection(object sender, RoutedEventArgs args)
    {
        if (!ReadBounds()) return;
        CloseLogicOverlay();
        SetView((_a + _b) / 2.0, (_b - _a) * 1.10);
    }

    private void DecodeSelection(object sender, RoutedEventArgs args)
    {
        if (!ReadBounds()) return;
        ReturnToBuses(sender, args);
        CloseLogicOverlay();
        if (_series != null)
        {
            SetView((_a + _b) / 2.0, (_b - _a) * 1.10);
            DecodeRange(new(_a, _b));
            return;
        }
        _rangeStart = _a; _rangeEnd = _b;
        if (_logic is { Pending: true } or { Failure: not null }) RunCurrentDecoder(sender, args);
        SetView((_a + _b) / 2.0, (_b - _a) * 1.10);
        ListLogic();
    }

    private void DecodeAll(object sender, RoutedEventArgs args)
    {
        ReturnToBuses(sender, args);
        CloseLogicOverlay();
        if (_series != null)
        {
            _a = 0;
            _b = _capture!.Count;
            ShowBounds();
            LogicOverview(sender, args);
            return;
        }
        _a = _rangeStart = 0; _b = _rangeEnd = _capture!.Count;
        if (_logic is { Pending: true } or { Failure: not null }) RunCurrentDecoder(sender, args);
        ShowBounds();
        ListLogic();
        LogicOverview(sender, args);
    }

    private void InitLogicPointer()
    {
        InitLogicDivider();
        InitLogicPanels();
        InitPulse();
        _frameTap.Tick += (_, _) =>
        {
            var frame = _pendingFrame;
            CancelLogicClick();
            if (!_closed && frame != null && ReferenceEquals(SelectedLogic, frame)) LocateLogicFrame();
        };
        LogicScroll.ViewChanged += (_, _) =>
        {
            if (LogicScroll.VerticalOffset == _drawnLogicTop) return;
            HidePulse();
            CancelLogicClick();
            ScheduleLogicDraw();
        };
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(CancelChannelKey), true);
        LogicPlot.PointerCanceled += (_, e) => { if (e.Pointer.PointerId == _dragPointer) EndChannelMove(false); };
        LogicPlot.Unloaded += (_, _) => { EndChannelMove(false); TimeSurface.ShowMarkerCursor(false); };
        foreach (var surface in new[] { LogicPlot, LogicRuler, LogicFlags, LogicMap, LinkedChart })
        {
            surface.PointerCanceled += (_, e) =>
            {
                if (_dragLogic == LogicDrag.Flag && e.Pointer.PointerId == _dragPointer) CancelMarkerDrag();
            };
            surface.PointerEntered += UpdateMarkerCursor;
            surface.PointerExited += (_, _) => TimeSurface.ShowMarkerCursor(false);
            surface.PointerPressed += LogicPressed;
            surface.PointerMoved += LogicMoved;
            surface.PointerReleased += LogicReleased;
            surface.PointerCaptureLost += (_, e) =>
            {
                if (e.Pointer.PointerId != _dragPointer) return;
                if (_dragLogic == LogicDrag.Channel) EndChannelMove(false);
                else if (_dragLogic == LogicDrag.Flag) CancelMarkerDrag();
                else if (_dragLogic != LogicDrag.None)
                {
                    _dragLogic = LogicDrag.None;
                    _dragMark = 0;
                    TimeSurface.ShowMarkerCursor(false);
                }
            };
            surface.PointerWheelChanged += (_, e) =>
            {
                if (_capture is not { } cap || _dragLogic != LogicDrag.None) return;
                var point = e.GetCurrentPoint(surface);
                if (point.Position.X < Axis || point.Properties.IsHorizontalMouseWheel) return;
                CancelLogicClick();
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
        ToolTipService.SetToolTip(LogicRuler, "拖动标尺选择时间区间。波形区滚轮缩放，左拖平移，右拖放大，双击添加时间标记。");
        foreach (var input in new[] { LogicStart, LogicEnd })
            input.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) ReadBounds(); };
    }

    private long PickSample(double x) => _left + (long)Math.Round((_right - _left) * Math.Clamp((x - Axis) / WaveWidth, 0, 1));

    private long CursorSample(double x)
    {
        long sample = PickSample(x);
        if (VisibleDetail is not { } cap || LogicSnap.IsChecked != true || IsDown(Windows.System.VirtualKey.Menu)) return sample;
        if (_snapPin == -2 && _timeline is { } axis)
        {
            if (axis.Marker(sample) is int i && axis.Cursor(i) is long snapped &&
                Math.Abs(snapped - sample) <= 6 * (_right - _left) / WaveWidth) return snapped;
            return sample;
        }
        return CurrentView.Snap(sample, 6 * (_right - _left) / WaveWidth,
            _snapPin < 0 ? cap.Channels.Where(c => _visiblePins.Contains(c.Id)) : new[] { cap.Channel(_snapPin) });
    }

    private void CancelLogicClick()
    {
        _frameTap.Stop();
        _pendingFrame = null;
        _lastClick = default;
    }

    private bool DoubleLogicTap(Canvas surface, Point point, ulong timestamp, int label = -1)
    {
        bool match = _tapSurface == surface && _tapLabel == label && _lastClick.Matches(point, timestamp);
        CancelLogicClick();
        if (match) return true;
        _lastClick = new(point, timestamp);
        _tapSurface = surface;
        _tapLabel = label;
        return false;
    }

    private int HitTimeMark(Canvas surface, double x)
    {
        if (_capture == null || _timeMarks.Items.Length == 0 || x < Axis) return 0;
        if (surface == LogicFlags) return _flagHits.FirstOrDefault(h => x >= h.Left && x <= h.Right).Id;
        if (surface == LogicPlot || surface == LinkedChart && _timeline != null)
            return _timeMarks.HitLine(_left, _right, WaveWidth, x - Axis);
        return 0;
    }

    private void UpdateMarkerCursor(object sender, PointerRoutedEventArgs e)
    {
        var surface = (Canvas)sender;
        bool hit = _dragLogic == LogicDrag.None ? HitTimeMark(surface, e.GetCurrentPoint(surface).Position.X) != 0
            : _dragLogic == LogicDrag.Flag && _dragMark != 0;
        TimeSurface.ShowMarkerCursor(hit);
    }

    private void LogicPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_capture == null || _dragLogic != LogicDrag.None) return;
        var surface = (Canvas)sender;
        if (SeriesViewPending && surface != LogicMap) return;
        var point = e.GetCurrentPoint(surface);
        double x = point.Position.X;
        HidePulse();
        WaveExpand.Focus(FocusState.Pointer);
        _frameTap.Stop();
        var layout = LogicRows();
        int row = surface == LogicPlot ? layout.IndexAt(point.Position.Y) : -1;
        if (surface == LogicPlot && row >= 0 && x < Axis && point.Properties.IsRightButtonPressed)
        {
            CancelLogicClick();
            ShowChannelMenu(layout.Pins[row], point.Position);
            e.Handled = true;
            return;
        }
        if (surface == LogicPlot && x < Axis && point.Properties.IsLeftButtonPressed)
        {
            if (row < 0 || !surface.CapturePointer(e.Pointer)) return;
            _dragPointer = e.Pointer.PointerId;
            _snapPin = layout.Pins[row];
            _pressPoint = e.GetCurrentPoint(LogicScroll).Position;
            if (point.Position.Y >= layout.Top(row + 1) - 7)
            {
                CancelLogicClick();
                _dragLogic = LogicDrag.Height;
                _resizePin = _snapPin;
                _resizeHeight = (int)layout.Height(row);
            }
            else BeginChannelMove(row, _pressPoint.Y);
            e.Handled = true;
            return;
        }
        bool zoom = point.Properties.IsRightButtonPressed && surface != LogicMap;
        if (x < Axis || !(point.Properties.IsLeftButtonPressed || zoom) || !surface.CapturePointer(e.Pointer)) return;
        _dragPointer = e.Pointer.PointerId;
        _pressPoint = point.Position;
        _timeDragging = false;
        _panLeft = _left;
        _snapPin = row >= 0 ? layout.Pins[row] : surface == LinkedChart ? -2 : -1;
        _dragMark = zoom ? 0 : HitTimeMark(surface, x);
        TimeSurface.ShowMarkerCursor(_dragMark != 0);
        if (!zoom && (surface == LogicFlags || _dragMark != 0))
        {
            _dragLogic = LogicDrag.Flag;
            _beforeDrag = _dragMark == 0 ? null : _timeMarks;
            _anchor = _dragMark == 0 ? PickSample(x) : _timeMarks.Sample(_dragMark);
            e.Handled = true;
            return;
        }
        _dragLogic = surface == LogicMap ? LogicDrag.Map : zoom ? LogicDrag.Zoom :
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
            bool tapped = _channelMove is { Active: false };
            EndChannelMove(at.X >= 0 && at.X <= LogicScroll.ActualWidth && at.Y >= 0 && at.Y <= LogicScroll.ActualHeight);
            if (tapped && Math.Abs(at.X - _pressPoint.X) < 5 &&
                DoubleLogicTap(LogicPlot, at, e.GetCurrentPoint(LogicPlot).Timestamp, _snapPin)) EditLogicChannel(_snapPin);
            e.Handled = true;
            return;
        }
        var surface = (Canvas)sender;
        var point = e.GetCurrentPoint(surface);
        var action = _dragLogic;
        bool click = !_timeDragging && Math.Abs(point.Position.X - _pressPoint.X) < 3 && Math.Abs(point.Position.Y - _pressPoint.Y) < 4;
        if (!click || action == LogicDrag.Height) LogicMoved(sender, e);
        _dragLogic = LogicDrag.None;
        surface.ReleasePointerCapture(e.Pointer);
        UpdateMarkerCursor(sender, e);
        e.Handled = true;
        if (action == LogicDrag.Height) return;
        if (action == LogicDrag.Flag)
        {
            FinishMarkerDrag();
            if (click && _dragMark == 0 && DoubleLogicTap(surface, point.Position, point.Timestamp))
                AddTimeMark(CursorSample(point.Position.X));
            _dragMark = 0;
            ScheduleLogicDraw();
            return;
        }
        if (action == LogicDrag.Zoom && !click && Math.Abs(point.Position.X - _pressPoint.X) >= 3 &&
            CursorSample(point.Position.X) != _anchor)
        {
            SetView((_a + _b) / 2d, (_b - _a) * 1.1);
            return;
        }
        if (!click || surface == LogicMap) return;
        if (action == LogicDrag.Zoom)
        {
            if (surface == LogicPlot && _snapPin >= 0) PinPulse(_snapPin, PulseSample(_pressPoint.X));
            return;
        }
        if (DoubleLogicTap(surface, point.Position, point.Timestamp))
        {
            AddTimeMark(CursorSample(point.Position.X));
            return;
        }
        if (surface != LogicPlot) return;
        int index = Array.FindIndex(_listed, f => f.Channel == _snapPin && f.Start <= _anchor && f.End > _anchor);
        // Show the frame immediately. Delay recentering so a second tap can
        // place a marker at the original time, even over a decoded byte.
        if (index >= 0)
        {
            _listing = true;
            LogicList.SelectedIndex = index;
            _listing = false;
            LogicList.ScrollIntoView(LogicList.SelectedItem);
            ShowLogicDetail();
            ScheduleLogicDraw();
            _pendingFrame = _listed[index];
            _frameTap.Start();
        }
    }

    private void LogicMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragLogic == LogicDrag.None)
        {
            UpdateMarkerCursor(sender, e);
            if (ReferenceEquals(sender, LogicPlot)) QueuePulse(e.GetCurrentPoint(LogicPlot).Position);
            return;
        }
        if (_capture is not { } cap || _dragPointer != e.Pointer.PointerId) return;
        if (_dragLogic == LogicDrag.Channel)
        {
            MoveChannel(e.GetCurrentPoint(LogicScroll).Position.Y);
            e.Handled = true;
            return;
        }
        if (_dragLogic == LogicDrag.Height)
        {
            ResizeLogicChannel(e.GetCurrentPoint(LogicScroll).Position.Y - _pressPoint.Y);
            e.Handled = true;
            return;
        }
        double x = e.GetCurrentPoint((Canvas)sender).Position.X;
        double dx = x - _pressPoint.X;
        e.Handled = true;
        if (!_timeDragging && Math.Abs(dx) < 3 && _dragLogic != LogicDrag.Map) return;
        _timeDragging = true;
        CancelLogicClick();
        if (_dragLogic == LogicDrag.Flag)
        {
            if (_dragMark == 0) return;
            _timeMarks = _timeMarks.Move(_dragMark, CursorSample(LogicX(_anchor) + dx));
            FollowLogicCursor(_timeMarks.Sample(_dragMark));
            UpdateLogicMeasure(_dragMark);
            return;
        }
        if (_dragLogic == LogicDrag.Map) { SetView((x - Axis) * cap.Count / WaveWidth, _right - _left); return; }
        if (_dragLogic == LogicDrag.Pan)
        {
            SetView(_panLeft + (.5 - dx / WaveWidth) * (_right - _left), _right - _left);
            return;
        }
        long sample = CursorSample(x);
        if (sample != _anchor && Math.Abs(dx) >= 2) { _a = Math.Min(_anchor, sample); _b = Math.Max(_anchor, sample); }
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

    private static void Band(Canvas area, Brush ink, double x, double y, double width, double height, double opacity, int zIndex = 0)
    {
        if (width <= 0 || height <= 0) return;
        var rect = new Rectangle { Fill = ink, Width = width, Height = height, Opacity = opacity, IsHitTestVisible = false };
        if (zIndex != 0) Canvas.SetZIndex(rect, zIndex);
        Shape(area, rect, x, y);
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

    private (LogicCapture Source, int Width, int Height, ulong Pins, Color Tone) _mapKey;
    private readonly Image _activity = new() { Stretch = Stretch.Fill, Opacity = .6, IsHitTestVisible = false };

    private void DrawOverview(LogicCapture cap, SolidColorBrush brush)
    {
        double scale = LogicLayout.XamlRoot.RasterizationScale;
        int width = Math.Max(1, (int)Math.Round(WaveWidth * scale));
        int height = (int)Math.Round(18 * scale);
        ulong mask = 0;
        foreach (int pin in _visiblePins) mask |= 1UL << pin;
        var key = (cap, width, height, mask, brush.Color);
        if (_mapKey != key)
        {
            var bitmap = new WriteableBitmap(width, height);
            var pixels = new uint[width * height];
            var color = brush.Color;
            uint bgra = 0xFF000000u | (uint)color.R << 16 | (uint)color.G << 8 | color.B;
            int stroke = Math.Max(1, (int)Math.Round(1.5 * scale));
            if (_seriesOverview is { } overview) overview.DrawActivity(_visiblePins, pixels, width, stroke, bgra);
            else LogicViewport.DrawOverview(_visiblePins.Select(cap.Channel), cap.Count, pixels, width, stroke, bgra);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(MemoryMarshal.AsBytes(pixels.AsSpan()));
            bitmap.Invalidate();
            _activity.Source = bitmap;
            _activity.Width = width / scale;
            _activity.Height = height / scale;
            _mapKey = key;
        }
        Shape(LogicMap, _activity, Axis, 4);
    }

    private void ClearLogicPlot()
    {
        LogicPlot.Children.Clear();
        LogicRuler.Children.Clear();
        LogicMap.Children.Clear();
        LogicFlags.Children.Clear();
        foreach (var previous in _logicLanes.Values) previous.Children.Clear();
        _logicLanes.Clear();
    }

    private void DrawLogic(LogicCapture cap)
    {
        if (LogicPlot.ActualWidth < 180) return;
        bool resumePulse = _deferredPulse || SeriesViewPending &&
            (_pulseTimer.IsEnabled || _hoverPulse != null || _pulseRead is { IsCancellationRequested: false });
        HidePulse();
        if (_series is { } series)
        {
            if (_sampleStop != null) return;
            // Keep the old traces, ruler, labels and scroll offset together until
            // the requested interval is available at the correct resolution.
            if (!PrepareSeriesPage(series, CurrentView))
            {
                _deferredPulse = resumePulse;
                return;
            }
            _drawnSeriesView = CurrentView;
        }
        if (resumePulse) QueuePulse(_pulsePoint);
        var map = LogicMap;
        var ruler = LogicRuler;
        var plot = LogicPlot;
        var layout = LogicRows();
        plot.Height = Math.Max(layout.Total, Math.Floor(LogicScroll.ActualHeight));
        _drawnLogicTop = LogicScroll.VerticalOffset;
        if (_focusLane is int target)
        {
            _focusLane = null;
            int index = Array.IndexOf(layout.Pins, target);
            if (index >= 0)
            {
                LogicScroll.UpdateLayout();
                // Realize the destination lanes now, even if ViewChanged arrives later.
                _drawnLogicTop = Math.Clamp(layout.Top(index) - 5, 0, LogicScroll.ScrollableHeight);
                if (!LogicScroll.ChangeView(null, _drawnLogicTop, null, true))
                    _drawnLogicTop = LogicScroll.VerticalOffset;
            }
        }
        ClearLogicPlot();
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
        if (_packetReport != null) DrawPacketTimeline(cap, violet);
        double first = LogicX(_a), last = LogicX(_b);
        if (HasLogicSelection)
        {
            double x = Math.Max(Axis, first), span = Math.Min(right, last) - x;
            Band(plot, blue, x, 0, span, plot.Height, .08);
            Band(ruler, blue, x, 23, span, 3, .75);
        }
        // At the end of a multi-hour capture a microsecond tick still needs all
        // its digits. Step in decimal milliseconds to avoid cumulative drift.
        double tickWidth = _series != null && cap.Ms(_right) >= 100000 && cap.Ms(_right - _left) < 100 ? 130 : 90;
        double perTick = cap.Ms(_right - _left) * tickWidth / WaveWidth;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(perTick)));
        decimal step = (decimal)(magnitude * new[] { 1, 2, 5, 10 }.FirstOrDefault(k => magnitude * k >= perTick, 10));
        decimal startMs = _left * 1000m / cap.Rate, endMs = _right * 1000m / cap.Rate;
        for (decimal tick = Math.Ceiling(startMs / step) * step; tick <= endMs; tick += step)
        {
            double x = Axis + (double)((tick - startMs) / (endMs - startMs)) * WaveWidth;
            Band(plot, ink, x, 0, 1, plot.Height, .16);
            Band(ruler, ink, x, 21, 1, 5, .55);
            if (x < Axis + tickWidth / 2 || x > right - tickWidth / 2) continue;
            Mark(ruler, tick.ToString("0.#########"), x - tickWidth / 2, 2, tickWidth, ink, true);
        }
        int row = 0;
        for (int index = 0; index < layout.Pins.Length; index++)
        {
            int pin = layout.Pins[index];
            var ch = (_seriesPage?.Detail ?? cap).Channel(pin);
            var tone = ChannelBrush(pin);
            double y = layout.Top(index), height = layout.Height(index);
            if (index != _channelMove?.From && (y + height + ChannelStyle.Maximum < _drawnLogicTop ||
                y > _drawnLogicTop + LogicScroll.ActualHeight + ChannelStyle.Maximum)) continue;
            var lane = new Canvas { Width = right, Height = height };
            _logicLanes.Add(index, lane);
            Shape(plot, lane, 0, y);
            Band(lane, ink, 0, 0, right, 1, .16);
            bool flip = StyleOf(pin).Flip;
            DrawChannelHeader(lane, ch, ink);
            AddHeightGrip(lane, ink);
            double labelStart = 0, labelEnd = 0;
            if (SelectedLogic is { } f && f.Channel == pin)
            {
                double from = Math.Max(Axis, LogicX(f.Start));
                Band(lane, tone, from, 1, Math.Min(right, LogicX(f.End)) - from, height - 2, .16);
                if (_highlightField is { } field)
                {
                    double x = Math.Max(Axis, LogicX(field.Start)), end = Math.Min(right, LogicX(field.End));
                    Band(lane, violet, x, 1, end - x, height - 2, .24);
                    string text = field.Value.Name + " = " + field.Value.Text + field.Value.Unit;
                    if (end - x > 17 && Mark(lane, text, x, height - 21, end - x, ink, true, requireFit: true))
                    {
                        labelStart = x;
                        labelEnd = end;
                    }
                }
            }
            DrawSignal(lane, flip ? ch with { Initial = !ch.Initial } : ch, tone.Color, row++);
            if (_edgeTarget is { } edge && edge.Pin == pin && edge.Time >= _left && edge.Time <= _right)
                Band(lane, tone, LogicX(edge.Time) - 1, 1, 2, height - 2, .9);
            if (DisplayedLogic is { Pending: false }) DrawByteLabels(lane, pin, _channelInk[pin], labelStart, labelEnd);
        }
        if (_channelMove is { Active: true } drag) ArrangeChannelMove(drag);
        if (_waveRows.Count > row) _waveRows.RemoveRange(row, _waveRows.Count - row);
        DrawTimeMarks(ink);
        if (_jointReady)
        {
            _logicHead = new Border { Width = 2, Height = plot.Height, Background = LogicBrush(6), IsHitTestVisible = false };
            Shape(plot, _logicHead, 0, 0);
            UpdateInstrumentCursor();
        }
    }

    private readonly List<Image> _waveRows = [];
    private uint[] _wavePixels = [];

    private (double Top, double Bottom) SignalInsets(double height)
    {
        if (DisplayedLogic is { Pending: true })
        {
            double inset = Math.Floor(height * .2);
            return (inset, inset);
        }
        return (Math.Min(9, Math.Floor((height - 25) / 3)), 25);
    }

    private (double Scale, int X, int Width, int Stroke) SignalPixels()
    {
        // Paint at the monitor's native resolution. No line joins, miter spikes
        // or fractional pen widths when multiple edges land on the same pixel.
        double scale = LogicLayout.XamlRoot.RasterizationScale;
        int stroke = Math.Max(1, (int)Math.Round(1.4 * scale));
        int x = (int)Math.Round(Axis * scale);
        int width = Math.Max(1, (int)Math.Round((Axis + WaveWidth) * scale) - x);
        return (scale, x, width, stroke);
    }

    private void DrawSignal(Canvas lane, LogicChannel ch, Color color, int row)
    {
        var (scale, x, width, stroke) = SignalPixels();
        // Leave room for byte labels only when the decode layer is active.
        var (inset, bottom) = SignalInsets(lane.Height);
        int y = (int)Math.Round(inset * scale) - stroke / 2;
        int height = (int)Math.Round((lane.Height - bottom - inset) * scale) + stroke;
        if (_waveRows.Count == row) _waveRows.Add(new Image { Stretch = Stretch.Fill, IsHitTestVisible = false });
        var image = _waveRows[row];
        if (image.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            image.Source = bitmap = new WriteableBitmap(width, height);
        if (_wavePixels.Length < width * height) _wavePixels = new uint[width * height];
        var pixels = _wavePixels.AsSpan(0, width * height);
        uint bgra = 0xFF000000u | (uint)color.R << 16 | (uint)color.G << 8 | color.B;
        if (_seriesPage?.Summary is { } summary)
            summary.DrawLane(CurrentView, ch.Id, StyleOf(ch.Id).Flip, pixels, width, stroke, bgra);
        else CurrentView.DrawSignal(ch, pixels, width, stroke, bgra);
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
                var brush = error ? LogicBrush(4) : f.Protocol != null ? LogicBrush(3) : color;
                Band(lane, brush, a, lane.Height - 21, b - a - 1, 18, f.Protocol != null ? .21 : .11);
                Mark(lane, label, a, lane.Height - 21, b - a, brush, true);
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
