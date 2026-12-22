using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const double JointAxis = 82;
    private double JointWidth => Math.Max(1, JointGraph.ActualWidth - JointAxis - 10);
    private double JointSpan => _jointEnd - _jointStart;
    private double JointX(double ms) => JointAxis + (ms - _jointStart) * JointWidth / JointSpan;
    private double Fraction(double x) => Math.Clamp((x - JointAxis) / JointWidth, 0, 1);
    private uint? _jointPointer;
    private double _jointAnchor, _panOrigin;
    private bool _jointDragged, _jointQueued;
    private readonly Image _jointImage = new() { Stretch = Stretch.Fill };
    private uint[] _jointPixels = [];

    private void ResizeJoint(object sender, SizeChangedEventArgs args) => SizeJoint();
    private void SizeJoint()
    {
        JointTitle.Visibility = ShowFlash(!_floating.ContainsKey(JointLayout) && JointLayout.ActualWidth > 500);
        bool narrow = JointLayout.ActualWidth < 815;
        JointName.Visibility = ShowFlash(!narrow);
        JointChannel.Width = narrow ? 132 : 164;
        JointTrace.Width = narrow ? 118 : 148;
        JointSource.Width = narrow ? 77 : 86;
        JointDirection.Width = 78;
        JointQuery.PlaceholderText = narrow ? "搜索" : "搜索文本、HEX、端点";
        JointMode.Width = 88;
        JointTime.Width = narrow ? 110 : 150;
    }

    private void ResizeJointGraph(object sender, SizeChangedEventArgs args) => DrawJoint();

    private void DrawJoint()
    {
        if (_closed || !_jointReady || _jointQueued || JointLayout.Visibility != Visibility.Visible) return;
        _jointQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _jointQueued = false;
            if (!_closed && JointLayout.Visibility == Visibility.Visible) RenderJoint();
        });
    }

    private void RenderJoint()
    {
        var canvas = JointLanes;
        double w = JointWidth, h = JointGraph.ActualHeight;
        if (w < 110 || h < 80) return;
        canvas.Children.Clear();
        double row = (h - 24) / 4;
        var ink = new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray);
        var serial = LogicBrush(0);
        var net = LogicBrush(1);
        var digital = LogicBrush(2);
        var meter = LogicBrush(3);
        void Lane(int i, string text, SolidColorBrush brush)
        {
            Mark(canvas, text, 5, 24 + row * (i + .5) - 9, JointAxis - 6, brush);
            Band(canvas, ink, 0, 23 + row * i, w + JointAxis, 1, .13);
        }
        Lane(0, "串口", serial);
        Lane(1, "网络", net);
        Lane(2, JointPin is { } selected ? "CH" + selected.Id : "逻辑", digital);
        Lane(3, JointSignal is { } signal ? "槽 " + signal.Slot + " · " + signal.Unit : "电源", meter);
        Mark(canvas, "时间 / ms", 5, 2, JointAxis - 5, ink);
        double target = JointSpan * 96 / w;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(target)));
        double step = new[] { 1, 2, 5, 10 }.First(n => n * magnitude >= target) * magnitude;
        double startTick = Math.Ceiling(_jointStart / step);
        for (int i = 0; i <= w / 96 + 1; i++)
        {
            double ms = (startTick + i) * step;
            if (ms > _jointEnd) break;
            double x = JointX(ms);
            Band(canvas, ink, x, 22, 1, h - 22, ms == 0 ? .48 : .14);
            if (x < JointAxis + 6 || x > JointAxis + w - 6) continue;
            Mark(canvas, ms.ToString("0.#######"), Math.Clamp(x - 44, JointAxis, JointAxis + w - 88), 2, 88, ink, true);
        }
        double scale = JointLayout.XamlRoot.RasterizationScale;
        int width = Math.Max(1, (int)Math.Round(w * scale));
        int height = Math.Max(8, (int)Math.Round(row * scale));
        int stroke = Math.Max(1, (int)Math.Round(scale * 1.4));
        int stride = height * width;
        if (_jointImage.Source is not WriteableBitmap image || image.PixelWidth != width || image.PixelHeight != height * 4)
        {
            image = new WriteableBitmap(width, height * 4);
            _jointImage.Source = image;
            _jointPixels = new uint[stride * 4];
        }
        Array.Clear(_jointPixels);
        static uint Color(SolidColorBrush b) => 0xff000000 | ((uint)b.Color.R << 16) | ((uint)b.Color.G << 8) | b.Color.B;
        int Pixel(double ms) => (int)Math.Clamp(Math.Floor((ms - _jointStart) * width / JointSpan), 0, width - 1);
        var events = new byte[width * 2];
        int first = ReplayPoint.LowerBound(_pointsAll, _jointStart);
        int[] counts = [0, 0];
        double[] previous = [-100, -100];
        for (int i = first; i < _pointsAll.Length && _pointsAll[i].Ms <= _jointEnd; i++)
        {
            var point = _pointsAll[i];
            int lane = (int)point.Entry.Source;
            int at = lane * width + Pixel(point.Ms);
            events[at] |= (byte)(point.Entry.Direction == Direction.TX ? 1 : point.Entry.Direction == Direction.RX ? 2 : 3);
            counts[lane]++;
            double x = JointX(point.Ms);
            if (row >= 42 && x - previous[lane] > 125 && x + 84 < JointAxis + w)
            {
                string sample = point.Entry.Format(JointMode.SelectedIndex, 12);
                if (sample.Length > 0)
                {
                    Mark(canvas, sample, x + 6, 24 + row * lane + (point.Entry.Direction == Direction.TX ? 0 : row - 20),
                        82, lane == 0 ? serial : net);
                    previous[lane] = x;
                }
            }
        }
        for (int i = 0; i < 2; i++)
        {
            if (counts[i] == 0)
            {
                Mark(canvas, _pointsAll.Length == 0 ? "载入日志或开始记录" : "当前范围无记录", JointAxis + 10, 24 + (i + .5) * row - 9, w - 12, ink);
                continue;
            }
            Band(canvas, ink, JointAxis, 24 + (i + .5) * row, w, 1, .24);
            uint tone = Color(i == 0 ? serial : net);
            for (int x = 0; x < width; x++)
            {
                int flag = events[i * width + x];
                if (flag == 0) continue;
                int y0 = (flag & 1) != 0 ? height / 6 : height / 2;
                int y1 = (flag & 2) != 0 ? height * 5 / 6 : height / 2;
                for (int y = y0; y <= y1; y++)
                    _jointPixels.AsSpan(i * stride + y * width + x, Math.Min(stroke + 1, width - x)).Fill(tone);
            }
        }
        if (JointPin is { } pin && ReplayCapture is { } cap)
        {
            double offset = _alignment.LogicMs;
            double start = Math.Max(_jointStart, -offset), end = Math.Min(_jointEnd, cap.Ms(cap.Count) - offset);
            if (end > start)
            {
                int x0 = Pixel(start), n = Pixel(end) - x0 + 1;
                long left = Math.Clamp((long)Math.Floor((start + offset) * cap.Rate / 1000), 0, cap.Count - 1);
                long right = Math.Clamp((long)Math.Ceiling((end + offset) * cap.Rate / 1000), left + 1, cap.Count);
                int pad = height / 5, lines = height - pad * 2;
                var raster = new uint[n * lines];
                new LogicViewport(left, right).DrawSignal(pin, raster, n, Math.Min(stroke, lines / 2), Color(digital));
                for (int y = 0; y < lines; y++)
                    Array.Copy(raster, y * n, _jointPixels, 2 * stride + (y + pad) * width + x0, n);
            }
        }
        else Mark(canvas, "载入 DSL 采集", JointAxis + 10, 24 + 2.5 * row - 9, w - 12, ink);
        if (JointSignal is { } trace && _power is { } power)
        {
            double period = power.Interval * 1000;
            double start = _alignment.PowerSeconds * 1000 + _jointStart;
            double low = Math.Max(0, Math.Ceiling(start / period - 1e-7));
            double high = Math.Min(power.Count - 1, Math.Floor((start + JointSpan) / period + 1e-7));
            if (high >= low)
            {
                var range = trace.Summarize((int)low, (int)high);
                if (range.Valid > 0 && row > 53)
                {
                    Mark(canvas, range.Max.ToString("G4"), 5, 24 + row * 3, JointAxis - 6, ink);
                    Mark(canvas, range.Min.ToString("G4"), 5, h - 18, JointAxis - 6, ink);
                }
                int Y(double value) => (int)Math.Round(height * (range.Max <= range.Min ? .5 :
                    .84 - .68 * (value - range.Min) / (range.Max - range.Min)));
                int? prior = null;
                uint color = Color(meter);
                for (int x = 0; x < width; x++)
                {
                    double t = start + x * JointSpan / width;
                    if (t + JointSpan / width < low * period || t > high * period) continue;
                    int a = (int)Math.Clamp(Math.Ceiling(t / period), low, high);
                    int b = (int)Math.Clamp(Math.Ceiling((t + JointSpan / width) / period) - 1, a, high);
                    if (a * period > t + JointSpan / width && x > 0)
                    {
                        if (prior != null) _jointPixels[3 * stride + prior.Value * width + x] = color;
                        continue;
                    }
                    var bin = trace.Summarize(a, b);
                    if (bin.Valid == 0) { prior = null; continue; }
                    int top = Y(bin.Max), bottom = Y(bin.Min);
                    for (int y = Math.Min(top, prior ?? top); y <= Math.Max(bottom, prior ?? bottom); y++)
                        _jointPixels[3 * stride + y * width + x] = color;
                    prior = Y(bin.Mean);
                }
            }
        }
        else Mark(canvas, "载入 DLOG 电源记录", JointAxis + 10, 24 + 3.5 * row - 9, w - 12, ink);
        using (var stream = image.PixelBuffer.AsStream()) stream.Write(MemoryMarshal.AsBytes(_jointPixels.AsSpan()));
        image.Invalidate();
        _jointImage.Width = w;
        _jointImage.Height = row * 4;
        Shape(canvas, _jointImage, JointAxis, 24);
        string hint = Linked ? "已联动" : _alignment != new BenchAlignment() ? "按参考点预览" : "起点预览 · 可对时";
        JointHint.Text = JointLayout.ActualWidth < 700 ? hint :
            hint + (JointLayout.ActualWidth < 860 ? "   ·   上 TX / 下 RX" : "   ·   上 TX / 下 RX   ·   滚轮缩放，拖动平移");
        ToolTipService.SetToolTip(JointGraph, "上 TX / 下 RX，点击定位，拖动平移，滚轮缩放，双击全览");
        JointPlay.IsEnabled = !_benchRecording && (_pointsAll.Length > 0 || ReplayCapture != null || _power != null);
        SaveReplayButton.IsEnabled = !_benchRecording && _pointsAll.Length > 0;
        ShowJointCursor();
    }

    private void ShowJointCursor(ReplayRow? exact = null)
    {
        JointLine.Children.Clear();
        if (_cursorMs >= _jointStart && _cursorMs <= _jointEnd)
            Band(JointLine, LogicBrush(6), JointX(_cursorMs), 20, 2, JointGraph.ActualHeight - 20, .95);
        JointTime.Text = $"{_cursorMs:0.######} ms";
        _jointUpdating = true;
        JointSeek.Value = Math.Clamp((_cursorMs - _fullStart) / (_fullEnd - _fullStart) * 100000, 0, 100000);
        _jointUpdating = false;
        SelectAtCursor(exact);
    }

    private void MoveJoint(double ms, ReplayRow? exact = null, bool sync = true)
    {
        _cursorMs = Math.Clamp(ms, _fullStart, _fullEnd);
        if (_cursorMs < _jointStart || _cursorMs > _jointEnd)
            JointView(_cursorMs - JointSpan * (_benchPlaying ? .12 : .5), JointSpan, sync);
        ShowJointCursor(exact);
        if (sync && Linked) UpdateInstrumentCursor();
    }

    private void JointView(double start, double span, bool sync = true)
    {
        double width = Math.Clamp(span, Math.Min(.0001, _fullEnd - _fullStart), _fullEnd - _fullStart);
        _jointStart = Math.Clamp(start, _fullStart, Math.Max(_fullStart, _fullEnd - width));
        _jointEnd = _jointStart + width;
        if (sync && Linked) PushJointView();
        DrawJoint();
    }

    private void JointZoom(double ratio, double fraction)
    {
        double span = JointSpan * ratio;
        JointView(_jointStart + fraction * (JointSpan - span), span);
    }
    private void JointZoomIn(object sender, RoutedEventArgs args) => JointZoom(.5, Fraction(JointX(_cursorMs)));
    private void JointZoomOut(object sender, RoutedEventArgs args) => JointZoom(2, Fraction(JointX(_cursorMs)));
    private void JointOverview(object sender, RoutedEventArgs args) => JointView(_fullStart, _fullEnd - _fullStart);
    private void JointReset(object sender, DoubleTappedRoutedEventArgs args) => JointOverview(sender, args);

    private void JointWheel(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(JointGraph);
        JointZoom(Math.Pow(1.5, -Math.Clamp(p.Properties.MouseWheelDelta / 120d, -6, 6)), Fraction(p.Position.X));
        e.Handled = true;
    }

    private void JointDown(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(JointGraph);
        if (!p.Properties.IsLeftButtonPressed || !JointGraph.CapturePointer(e.Pointer)) return;
        StopPlayback();
        _jointPointer = e.Pointer.PointerId;
        _jointAnchor = p.Position.X;
        _jointDragged = false;
        _panOrigin = _jointStart;
    }

    private void JointMove(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _jointPointer) return;
        double delta = e.GetCurrentPoint(JointGraph).Position.X - _jointAnchor;
        if (!_jointDragged && Math.Abs(delta) < 4) return;
        _jointDragged = true;
        JointView(_panOrigin - delta * JointSpan / JointWidth, JointSpan);
    }

    private void JointLost(object sender, PointerRoutedEventArgs e) => _jointPointer = null;
    private void JointUp(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _jointPointer) return;
        var p = e.GetCurrentPoint(JointGraph).Position;
        JointGraph.ReleasePointerCapture(e.Pointer);
        if (_jointDragged) return;
        double ms = _jointStart + Fraction(p.X) * JointSpan;
        int lane = (int)Math.Floor((p.Y - 24) * 4 / Math.Max(1, JointGraph.ActualHeight - 24));
        if (lane is 0 or 1)
        {
            double tolerance = 6 * JointSpan / JointWidth;
            int index = ReplayPoint.LowerBound(_pointsAll, ms - tolerance);
            ReplayPoint? hit = null;
            for (; index < _pointsAll.Length && _pointsAll[index].Ms <= ms + tolerance; index++)
            {
                var point = _pointsAll[index];
                if ((int)point.Entry.Source == lane && (hit == null || Math.Abs(ms - hit.Ms) > Math.Abs(ms - point.Ms))) hit = point;
            }
            if (hit != null)
            {
                MoveJoint(hit.Ms, _playRows.FirstOrDefault(r => r.Point == hit));
                return;
            }
        }
        MoveJoint(ms);
    }
}
