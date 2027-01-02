using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SkiaSharp;
using Windows.Foundation;
using Windows.UI;

namespace FluentUartAssist;

// A time window over hardware samples. The caller owns the monotonically ordered UI-thread buffer.
internal sealed partial class LyLinkPlot : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly TextBlock _empty = new()
    {
        Text = "等待功耗采样",
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Canvas _cursor = new() { Visibility = Visibility.Collapsed };
    private readonly Line _rule = new() { StrokeThickness = 1, Opacity = .7 };
    private readonly Ellipse _dot = new() { Width = 9, Height = 9, StrokeThickness = 2 };
    private readonly TextBlock _reading = new() { FontSize = 13 };
    private readonly Border _tip = new()
    {
        Padding = new(10, 5, 10, 6),
        CornerRadius = new(5),
        BorderThickness = new(1)
    };
    private IReadOnlyList<LyLinkSample> _samples = [];
    private int _channel, _first;
    private double _seconds = 10;
    private double? _requestedEnd;
    private LyLinkSample? _a, _b;
    public Action<double, double>? Mark { get; set; }
    public Action<int, double>? Zoom { get; set; }
    public Action<double, double>? Range { get; set; }
    public bool Logarithmic { get; set; }
    public IReadOnlyList<double> Marks { get; set; } = [];
    private readonly Rectangle _selection = new() { Visibility = Visibility.Collapsed,
        Fill = new SolidColorBrush(Color.FromArgb(54, 54, 147, 237)), IsHitTestVisible = false };
    private double? _anchor;
    private bool _compact, _dark;
    private const float Left = 71;
    private float _top, _bottom, _right;
    private double _end, _low, _span;
    private Point? _pointer;

    public LyLinkPlot()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _tip.Child = _reading;
        _cursor.Children.Add(_rule);
        _cursor.Children.Add(_dot);
        _cursor.Children.Add(_tip);
        Children.Add(new Canvas { Children = { _image, _cursor }, IsHitTestVisible = false });
        Children.Add(_empty);
        SizeChanged += (_, _) => Draw();
        Children.Add(new Canvas { Children = { _selection }, IsHitTestVisible = false });
        PointerPressed += (_, e) =>
        {
            var p = e.GetCurrentPoint(this);
            if (Range == null || _image.Source == null || !p.Properties.IsLeftButtonPressed ||
                p.Position.X < Left || p.Position.X > _right || !CapturePointer(e.Pointer)) return;
            _anchor = p.Position.X;
        };
        PointerMoved += (_, e) =>
        {
            _pointer = e.GetCurrentPoint(this).Position;
            if (_anchor is double x)
            {
                double end = Math.Clamp(_pointer.Value.X, Left, _right);
                Canvas.SetLeft(_selection, Math.Min(x, end));
                Canvas.SetTop(_selection, _top);
                _selection.Height = _bottom - _top;
                _selection.Width = Math.Abs(x - end);
                _selection.Visibility = Visibility.Visible;
            }
            ReadCursor();
        };
        PointerCaptureLost += (_, _) => { _anchor = null; _selection.Visibility = Visibility.Collapsed; };
        PointerReleased += (_, e) =>
        {
            if (_anchor is not double x) return;
            double end = Math.Clamp(e.GetCurrentPoint(this).Position.X, Left, _right);
            ReleasePointerCapture(e.Pointer);
            if (Math.Abs(end - x) < 5) return;
            double Time(double at) => _end + (at - _right) * _seconds / (_right - Left);
            Range?.Invoke(Time(Math.Min(x, end)), Time(Math.Max(x, end)));
            e.Handled = true;
        };
        PointerExited += (_, _) => HideCursor();
        PointerCanceled += (_, _) => HideCursor();
        Tapped += (_, e) =>
        {
            if (Mark == null || _image.Source == null) return;
            var p = e.GetPosition(this);
            if (p.X < Left || p.X > _right || p.Y < _top || p.Y > _bottom) return;
            double step = _seconds / (_right - Left);
            Mark(_end + (p.X - _right) * step, 4 * step);
            e.Handled = true;
        };
        PointerWheelChanged += (_, e) =>
        {
            if (Zoom == null || _right <= Left) return;
            var pointer = e.GetCurrentPoint(this);
            var p = pointer.Position;
            if (p.X < Left || p.X > _right || p.Y < _top || p.Y > _bottom) return;
            int delta = pointer.Properties.MouseWheelDelta;
            if (delta == 0 || pointer.Properties.IsHorizontalMouseWheel) return;
            Zoom(Math.Sign(delta), (_right - p.X) / (_right - Left));
            e.Handled = true;
        };
        Unloaded += (_, _) => HideCursor();
    }

    public void Update(IReadOnlyList<LyLinkSample> points, int channel, double seconds, bool compact, bool dark,
        double? end = null, LyLinkSample? a = null, LyLinkSample? b = null)
    {
        _samples = points;
        _channel = channel;
        _seconds = Math.Max(.1, seconds);
        _requestedEnd = end;
        _a = a;
        _b = b;
        _compact = compact;
        if (_rule.Stroke == null || _dark != dark)
        {
            _dark = dark;
            _dot.Stroke = _rule.Stroke = new SolidColorBrush(dark
                ? Color.FromArgb(255, 100, 191, 255) : Color.FromArgb(255, 0, 109, 207));
            _dot.Fill = _tip.Background = new SolidColorBrush(dark
                ? Color.FromArgb(255, 34, 36, 41) : Microsoft.UI.Colors.White);
            _tip.BorderBrush = new SolidColorBrush(Color.FromArgb(100, 34, 133, 224));
            _reading.Foreground = new SolidColorBrush(dark ? Microsoft.UI.Colors.White : Color.FromArgb(255, 27, 46, 71));
            _empty.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 165, 179, 196) : Color.FromArgb(255, 94, 111, 130));
        }
        Draw();
    }

    private double Value(int i)
    {
        var s = _samples[i];
        return _channel switch { 1 => s.Volts, 2 => s.Milliwatts, _ => s.Milliamps };
    }

    private float X(int index) => XFor(_samples[index].Seconds);
    private float XFor(double time) => _right + (float)((time - _end) / _seconds * (_right - Left));
    private float Y(double value) => _bottom - (float)(((Logarithmic ? LyLinkPowerAnalysis.SymLog(value) : value)
        - _low) / _span * (_bottom - _top));

    public byte[] Png()
    {
        if (_image.Source is not WriteableBitmap image) throw new InvalidOperationException("没有可保存的波形。");
        using var layer = new SKBitmap(image.PixelWidth, image.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var pixels = image.PixelBuffer.AsStream()) pixels.ReadExactly(layer.GetPixelSpan());
        using var output = new SKBitmap(layer.Width, layer.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(output);
        canvas.Clear(_dark ? new SKColor(38, 41, 48) : SKColors.White);
        canvas.DrawBitmap(layer, 0, 0);
        using var encoded = output.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
    private (double Factor, string Unit) UnitFor(double magnitude) => _channel switch
    {
        1 => (1, "V"),
        2 => magnitude is > 0 and < 1 ? (1000, "µW") : (1, "mW"),
        _ => magnitude is > 0 and < 1 ? (1000, "µA") : (1, "mA")
    };

    private void Draw()
    {
        _cursor.Visibility = Visibility.Collapsed;
        float w = (float)ActualWidth, h = (float)ActualHeight;
        _right = w - 16;
        _top = _compact ? 11 : 14;
        _bottom = h - (_compact ? 24 : 27);
        if (w < 140 || h < 70 || _samples.Count == 0)
        {
            _image.Source = null;
            _empty.Text = _requestedEnd != null ? "窗口内没有采样点" : "等待功耗采样";
            _empty.Visibility = Visibility.Visible;
            return;
        }
        _end = _requestedEnd ?? _samples[^1].Seconds;
        _first = LyLinkPowerAnalysis.LowerBound(_samples, _end - _seconds);
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (int i = _first; i < _samples.Count; i++)
        {
            double value = Value(i);
            if (!double.IsFinite(value)) continue;
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        if (min > max)
        {
            _image.Source = null;
            _empty.Visibility = Visibility.Visible;
            return;
        }
        _empty.Visibility = Visibility.Collapsed;
        var (factor, unit) = UnitFor(Math.Max(Math.Abs(min), Math.Abs(max)));
        // Use a non-zero scale for flat readings, with enough precision for a single µA or mV.
        int rows = _bottom - _top >= 92 ? 4 : 2;
        double padding = Math.Max(_channel == 1 ? .002 : .002 / factor, (max - min) * .10);
        if (min == max) padding = Math.Max(padding, Math.Abs(max) * .015);
        double step = Math.Pow(10, Math.Floor(Math.Log10((max - min + 2 * padding) * factor / rows)));
        _low = Math.Floor((min - padding) * factor / step) * step / factor;
        if (min >= 0 && _low < 0) _low = 0;
        double tick = Math.Ceiling((max + padding - _low) * factor / (rows * step)) * step;
        _span = tick * rows / factor;
        if (Logarithmic)
        {
            double a = LyLinkPowerAnalysis.SymLog(min), b = LyLinkPowerAnalysis.SymLog(max);
            double margin = Math.Max(.01, (b - a) * .03);
            _low = Math.Min(0, a - margin);
            _span = Math.Max(0, b + margin) - _low;
        }
        float dpi = (float)Math.Min(XamlRoot?.RasterizationScale ?? 1, Math.Sqrt(6_000_000 / (w * h)));
        int width = (int)Math.Ceiling(w * dpi), height = (int)Math.Ceiling(h * dpi);
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(dpi);
        using var grid = new SKPaint { Color = _dark ? new SKColor(218, 230, 255, 27) : new SKColor(53, 85, 127, 27), StrokeWidth = 1 / dpi };
        using var label = new SKPaint { Color = _dark ? new SKColor(165, 179, 196) : new SKColor(94, 111, 130), IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, _compact ? 11 : 12);
        for (int i = 0; i <= rows; i++)
        {
            float y = _bottom - (_bottom - _top) * i / rows;
            canvas.DrawLine(Left, y, _right, y, grid);
            double raw = Logarithmic ? LyLinkPowerAnalysis.Unscale(_low + _span * i / rows) * factor : _low * factor + tick * i;
            string number = raw.ToString(Logarithmic ? "G4" : "0.####");
            canvas.DrawText(i == rows ? number + " " + unit : number, Left - 7, y + 4, SKTextAlign.Right, font, label);
        }
        int columns = _right - Left < 280 ? 2 : _seconds % 5 == 0 ? 5 : 4;
        for (int i = 0; i <= columns; i++)
        {
            float x = Left + (_right - Left) * i / columns;
            canvas.DrawLine(x, _top, x, _bottom, grid);
            double offset = (double)_seconds * (i - columns) / columns;
            double time = _requestedEnd == null ? offset : _end + offset;
            canvas.DrawText($"{time:0.###} s", x, h - 6, i == columns ? SKTextAlign.Right : SKTextAlign.Center, font, label);
        }
        DrawSignal(canvas, dpi);
        DrawMarkers(canvas);
        if (_image.Source is not WriteableBitmap target || target.PixelWidth != width || target.PixelHeight != height)
            _image.Source = target = new WriteableBitmap(width, height);
        _image.Width = w;
        _image.Height = h;
        using (var stream = target.PixelBuffer.AsStream()) stream.Write(bitmap.GetPixelSpan());
        target.Invalidate();
        ReadCursor();
    }

    private void DrawSignal(SKCanvas canvas, float dpi)
    {
        var blue = _dark ? new SKColor(100, 191, 255) : new SKColor(0, 109, 207);
        using var shade = SKShader.CreateLinearGradient(new SKPoint(0, _top), new SKPoint(0, _bottom),
            new[] { blue.WithAlpha(_dark ? (byte)86 : (byte)52), blue.WithAlpha(4) }, SKShaderTileMode.Clamp);
        using var wash = new SKPaint { Shader = shade, IsAntialias = true };
        using var stroke = new SKPaint
        {
            Color = blue,
            IsAntialias = true,
            StrokeWidth = 1.65f,
            Style = SKPaintStyle.Stroke,
            StrokeJoin = SKStrokeJoin.Round
        };
        using var area = new SKPath();
        using var line = new SKPath();
        using var dot = new SKPaint { Color = blue, IsAntialias = true };
        int start = -1, last = -1;
        void Append(int i)
        {
            if (i == last) return;
            float x = X(i), y = Y(Value(i));
            if (start < 0)
            {
                start = i;
                area.MoveTo(x, _bottom);
                line.MoveTo(x, y);
            }
            else line.LineTo(x, y);
            area.LineTo(x, y);
            last = i;
        }
        void Finish()
        {
            if (start < 0) return;
            if (start == last) canvas.DrawCircle(X(last), Y(Value(last)), 1.8f, dot);
            area.LineTo(X(last), _bottom);
            area.Close();
            start = -1;
        }
        // Time buckets are one physical pixel wide. Retain first, last and both extrema in acquisition order.
        for (int i = _first; i < _samples.Count;)
        {
            double min = Value(i), max = min;
            if (!double.IsFinite(min)) { Finish(); i++; continue; }
            if (_samples[i].Gap) Finish();
            int bucket = (int)(X(i) * dpi), first = i, low = i, high = i;
            while (++i < _samples.Count && !_samples[i].Gap && (int)(X(i) * dpi) == bucket)
            {
                double value = Value(i);
                if (!double.IsFinite(value)) break;
                if (value < min) { min = value; low = i; }
                if (value > max) { max = value; high = i; }
            }
            Append(first);
            Append(Math.Min(low, high));
            Append(Math.Max(low, high));
            Append(i - 1);
        }
        Finish();
        canvas.DrawPath(area, wash);
        canvas.DrawPath(line, stroke);
        if (last != _samples.Count - 1) return;
        float yEnd = Y(Value(last));
        dot.Color = blue.WithAlpha(42);
        canvas.DrawCircle(X(last), yEnd, 7, dot);
        dot.Color = _dark ? new SKColor(34, 36, 41) : SKColors.White;
        canvas.DrawCircle(X(last), yEnd, 4.5f, dot);
        dot.Color = blue;
        canvas.DrawCircle(X(last), yEnd, 3, dot);
    }

    private void DrawMarkers(SKCanvas canvas)
    {
        if (_a == null && _b == null && Marks.Count == 0) return;
        using var paint = new SKPaint { IsAntialias = true, StrokeWidth = 1.25f };
        using var font = new SKFont(SKTypeface.Default, 12);
        if (_a is { } a && _b is { } b)
        {
            float l = XFor(Math.Min(a.Seconds, b.Seconds)), r = XFor(Math.Max(a.Seconds, b.Seconds));
            paint.Color = new SKColor(60, 135, 215, 29);
            if (r >= Left && l <= _right) canvas.DrawRect(new SKRect(Math.Max(Left, l), _top, Math.Min(r, _right), _bottom), paint);
        }
        void Marker(LyLinkSample? p, string text, SKColor color, float top)
        {
            if (p is not { } sample || sample.Seconds > _end || sample.Seconds < _end - _seconds) return;
            float x = XFor(sample.Seconds);
            paint.Color = color;
            canvas.DrawLine(x, _top, x, _bottom, paint);
            canvas.DrawCircle(x, Y(LyLinkPowerAnalysis.Value(sample, _channel)), 4, paint);
            canvas.DrawRoundRect(new SKRect(x - 9, top, x + 9, top + 17), 3, 3, paint);
            paint.Color = SKColors.White;
            canvas.DrawText(text, x, top + 13, SKTextAlign.Center, font, paint);
        }
        for (int i = 0; i < Marks.Count; i++)
        {
            float x = XFor(Marks[i]);
            if (x < Left || x > _right) continue;
            paint.Color = _dark ? new SKColor(209, 177, 250) : new SKColor(113, 70, 181);
            canvas.DrawLine(x, _top, x, _bottom, paint);
            canvas.DrawText($"M{i+1}", x, _bottom - 6, SKTextAlign.Center, font, paint);
        }
        Marker(_a, "A", new SKColor(0, 127, 108), _top);
        Marker(_b, "B", new SKColor(170, 80, 17), _top + 19);
    }

    private void HideCursor()
    {
        _pointer = null;
        _cursor.Visibility = Visibility.Collapsed;
    }

    private void ReadCursor()
    {
        _cursor.Visibility = Visibility.Collapsed;
        if (_pointer is not Point p || _image.Source == null || _samples.Count <= _first ||
            p.X < Left || p.X > _right || p.Y < _top || p.Y > _bottom) return;
        // Snap to a real sample. Do not fabricate values before acquisition or inside a missing block.
        double step = _seconds / (_right - Left);
        int index = LyLinkPowerAnalysis.Nearest(_samples, _end + (p.X - _right) * step, 4 * step);
        if (index < _first) return;
        float x = X(index);
        double value = Value(index);
        if (!double.IsFinite(value)) return;
        var (factor, unit) = UnitFor(Math.Abs(value));
        _rule.X1 = _rule.X2 = x;
        _rule.Y1 = _top;
        _rule.Y2 = _bottom;
        Canvas.SetLeft(_dot, x - 4.5);
        Canvas.SetTop(_dot, Y(value) - 4.5);
        double shown = _samples[index].Seconds - (_requestedEnd == null ? _end : 0);
        _reading.Text = $"{shown:0.000000} s     {value * factor:0.######} {unit}";
        _tip.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        var size = _tip.DesiredSize;
        double tx = x + 12 + size.Width > _right ? x - 12 - size.Width : x + 12;
        Canvas.SetLeft(_tip, Math.Clamp(tx, 0, Math.Max(0, ActualWidth - size.Width)));
        Canvas.SetTop(_tip, Math.Clamp(Y(value) - size.Height - 10, 0, Math.Max(0, _bottom - size.Height)));
        _cursor.Visibility = Visibility.Visible;
    }
}
