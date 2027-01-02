using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace FluentUartAssist;

/// <summary>One x position per received row. A disconnected sample never bridges two strokes.</summary>
internal sealed partial class LyLinkScopePlot : Grid
{
    private const float Left = 78, Top = 16;
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly TextBlock _reading = new() { FontFamily = new("Consolas"), FontSize = 13 };
    private readonly Border _tip = new() { CornerRadius = new(5), Padding = new(9, 6, 9, 6) };
    private readonly Border _rule = new() { Width = 1 };
    private readonly Canvas _overlay = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private SKBitmap? _surface;
    private XamlRoot? _root;
    private double _dpi;
    private float _right, _bottom;
    private double? _pointer;
    private LyLinkScopeSample[] _points = [];
    private IReadOnlyList<string> _names = [];
    private int _mask, _rate;
    private long? _trigger;
    private double? _level;
    private double _min, _max;
    private bool _dark;
    private int _triggerChannel;
    private (double Low, double High)[]? _bounds;
    private LyLinkScopeScale[] _scales = [];
    private static readonly string[] ExtraDark = ["8AEDE2", "D6B1FF", "DBEA7C", "FAAD90", "D3C1A5", "9DC1FB", "BDE9A9", "FF98DF"];
    private static readonly string[] ExtraLight = ["007065", "685594", "577400", "B63700", "795948", "314CA3", "18711F", "953482"];
    internal static string Color(int i, bool dark) => i < 8 ? LyLinkWatchPlot.ColorHex(i, dark) : (dark ? ExtraDark : ExtraLight)[i - 8];
    private float LaneHeight => (_bottom - Top) / Math.Max(1, System.Numerics.BitOperations.PopCount((uint)_mask));
    private float LaneTop(int ch) => Top + LaneHeight * System.Numerics.BitOperations.PopCount((uint)(_mask & ((1 << ch) - 1)));

    public LyLinkScopePlot()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _tip.Child = _reading;
        _overlay.Children.Add(_rule);
        _overlay.Children.Add(_tip);
        Children.Add(new Canvas { IsHitTestVisible = false, Children = { _image, _overlay } });
        Loaded += (_, _) =>
        {
            _root = XamlRoot;
            if (_root != null) _root.Changed += CheckScale;
            Draw();
        };
        Unloaded += (_, _) =>
        {
            if (_root != null) _root.Changed -= CheckScale;
            _root = null;
            _surface?.Dispose();
            _surface = null;
            _image.Source = null;
            Hide();
        };
        SizeChanged += (_, _) => Draw();
        PointerMoved += (_, e) => { _pointer = e.GetCurrentPoint(this).Position.X; Read(); };
        PointerExited += (_, _) => Hide();
        PointerCanceled += (_, _) => Hide();
    }

    private void CheckScale(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_dpi != sender.RasterizationScale) Draw();
    }

    public void Update(LyLinkScopeSample[] points, IReadOnlyList<string> names, int mask, int rate, bool dark,
        double min, double max, long? trigger, double? level,
        int triggerChannel, (double Low, double High)[]? bounds, LyLinkScopeScale[] scales)
    {
        _triggerChannel = triggerChannel;
        _bounds = bounds;
        _scales = scales;
        _points = points;
        _names = names;
        _mask = mask;
        _rate = rate;
        _dark = dark;
        _trigger = trigger;
        _level = level;
        _min = min;
        _max = max;
        Draw();
    }

    private float X(int index) => Left + (_right - Left) * index / Math.Max(1, _points.Length - 1);
    private float Y(double value) => _bottom - (float)Math.Clamp((value - _min) / (_max - _min), -1, 2) * (_bottom - Top);
    private float LaneY(int ch, double value)
    {
        if (_bounds == null) return Y(value);
        var (low, high) = _bounds[ch];
        return LaneTop(ch) + 4 + (LaneHeight - 8) *
            (1 - (float)Math.Clamp((value - low) / (high - low), -1, 2));
    }
    private string XText(long index) => _rate == 0 ? $"#{index}" :
        ((double)index / _rate).ToString("0.########", CultureInfo.InvariantCulture) + " s";
    private static string Value(double number) => number.ToString("G5", CultureInfo.InvariantCulture);

    private void Draw()
    {
        if (_root == null) return;
        float w = (float)ActualWidth, h = (float)ActualHeight;
        _right = w - 12;
        _bottom = h - 29;
        _overlay.Visibility = Visibility.Collapsed;
        if (_points.Length == 0 || w < 180 || h < 110 || _max <= _min) { _image.Source = null; return; }
        _dpi = _root.RasterizationScale;
        float scale = (float)Math.Min(_dpi, Math.Sqrt(5000000 / (w * h)));
        int width = (int)Math.Ceiling(w * scale), height = (int)Math.Ceiling(h * scale);
        if (_surface == null || _surface.Width != width || _surface.Height != height)
        {
            _surface?.Dispose();
            _surface = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        }
        using var canvas = new SKCanvas(_surface);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale);
        using var grid = new SKPaint { Color = _dark ? new(218, 234, 255, 38) : new(48, 72, 108, 37), StrokeWidth = 1 / scale };
        using var label = new SKPaint { Color = _dark ? new(185, 197, 218) : new(86, 105, 132), IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 11);
        int lines = Math.Clamp((int)((_bottom - Top) / 36), 2, 8);
        if (_bounds != null)
        {
            for (int ch = 0; ch < _names.Count; ch++)
            {
                if ((_mask & (1 << ch)) == 0) continue;
                float y = LaneTop(ch);
                canvas.DrawLine(0, y, _right, y, grid);
                canvas.DrawLine(Left, y + LaneHeight / 2, _right, y + LaneHeight / 2, grid);
                var (lo, hi) = _bounds[ch];
                canvas.DrawText(Value(hi), Left - 7, y + 13, SKTextAlign.Right, font, label);
                canvas.DrawText(Value(lo), Left - 7, y + LaneHeight - 7, SKTextAlign.Right, font, label);
                var old = label.Color;
                label.Color = new SKColor(0xff000000u | Convert.ToUInt32(Color(ch, _dark), 16));
                string name = _names[ch].Length > 9 ? _names[ch][..8] + "…" : _names[ch];
                canvas.DrawText(name, Left - 7, y + LaneHeight / 2 + 4, SKTextAlign.Right, font, label);
                label.Color = old;
            }
        }
        else for (int i = 0; i <= lines; i++)
        {
            double value = _min + (_max - _min) * i / lines;
            float y = Y(value);
            canvas.DrawLine(Left, y, _right, y, grid);
            canvas.DrawText(Value(value), Left - 8, y + 4, SKTextAlign.Right, font, label);
        }
        int cols = Math.Min(_points.Length - 1, Math.Clamp((int)((_right - Left) / 115), 1, 8));
        for (int i = 0; i <= cols; i++)
        {
            int index = i * (_points.Length - 1) / Math.Max(1, cols);
            float x = X(index);
            canvas.DrawLine(x, Top, x, _bottom, grid);
            canvas.DrawText(XText(_points[index].Index), x, _bottom + 18,
                i == 0 ? SKTextAlign.Left : i == cols ? SKTextAlign.Right : SKTextAlign.Center, font, label);
        }
        canvas.Save();
        canvas.ClipRect(new SKRect(Left - 1, Top - 1, _right + 1, _bottom + 1));
        using var marker = new SKPaint { Color = _dark ? new(255, 198, 95) : new(182, 106, 4), StrokeWidth = 1 };
        if (_level is double level && (_mask & (1 << _triggerChannel)) != 0 &&
            (_bounds == null ? level >= _min && level <= _max :
            level >= _bounds[_triggerChannel].Low && level <= _bounds[_triggerChannel].High))
        {
            float y = LaneY(_triggerChannel, level);
            for (float x = Left; x < _right; x += 8) canvas.DrawLine(x, y, x + 4, y, marker);
        }
        if (_trigger is long trigger && trigger >= _points[0].Index && trigger <= _points[^1].Index)
        {
            float x = X((int)(trigger - _points[0].Index));
            canvas.DrawLine(x, Top, x, _bottom, marker);
            canvas.DrawText("T", x + 3, Top + 12, SKTextAlign.Left, font, marker);
        }
        for (int channel = 0; channel < _names.Count; channel++)
        {
            if ((_mask & (1 << channel)) == 0) continue;
            canvas.Save();
            if (_bounds != null) canvas.ClipRect(SKRect.Create(Left, LaneTop(channel), _right - Left, LaneHeight));
            DrawChannel(canvas, scale, channel);
            canvas.Restore();
        }
        canvas.Restore();
        if (_image.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            _image.Source = bitmap = new WriteableBitmap(width, height);
        _image.Width = w;
        _image.Height = h;
        using (var output = bitmap.PixelBuffer.AsStream()) output.Write(_surface.GetPixelSpan());
        bitmap.Invalidate();
        Read();
    }

    private void DrawChannel(SKCanvas canvas, float scale, int channel)
    {
        var color = new SKColor(0xff000000u | Convert.ToUInt32(Color(channel, _dark), 16));
        using var line = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, IsAntialias = true,
            StrokeWidth = 1.6f, StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round };
        using var dot = new SKPaint { Color = color, IsAntialias = true };
        using var path = new SKPath();
        int start = -1, previous = -1;
        void Vertex(int i)
        {
            if (i == previous) return;
            float x = X(i), y = LaneY(channel, _points[i].Values[channel]);
            if (start < 0) { start = i; path.MoveTo(x, y); }
            else path.LineTo(x, y);
            previous = i;
        }
        void Break()
        {
            if (start >= 0 && start == previous) canvas.DrawCircle(X(start), LaneY(channel, _points[start].Values[channel]), 2, dot);
            start = -1;
        }
        // Preserve spikes in both directions even if many samples land on one display pixel.
        for (int i = 0; i < _points.Length;)
        {
            if (_points[i].Gap) Break();
            int first = i, lo = i, hi = i, bucket = (int)(X(i) * scale);
            while (++i < _points.Length && !_points[i].Gap && (int)(X(i) * scale) == bucket)
            {
                double value = _points[i].Values[channel];
                if (value < _points[lo].Values[channel]) lo = i;
                if (value > _points[hi].Values[channel]) hi = i;
            }
            Vertex(first);
            Vertex(Math.Min(lo, hi));
            Vertex(Math.Max(lo, hi));
            Vertex(i - 1);
        }
        Break();
        canvas.DrawPath(path, line);
    }

    private void Hide() { _pointer = null; _overlay.Visibility = Visibility.Collapsed; }
    private void Read()
    {
        _overlay.Visibility = Visibility.Collapsed;
        if (_image.Source == null || _pointer is not double x || x < Left || x > _right || _points.Length == 0) return;
        int i = (int)Math.Round((x - Left) * (_points.Length - 1) / (_right - Left));
        i = Math.Clamp(i, 0, _points.Length - 1);
        var sample = _points[i];
        _reading.Text = $"#{sample.Index}   收到 {sample.Received:0.###} s" + (_rate == 0 ? "" : "   换算 " + XText(sample.Index)) + string.Concat(_names.Select((name, c) =>
            (_mask & (1 << c)) == 0 ? "" : $"\n{name}  {sample.Values[c]:G7} {_scales[c].Unit}"));
        _reading.Foreground = new SolidColorBrush(_dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        _tip.Background = new SolidColorBrush(_dark ? Windows.UI.Color.FromArgb(238, 34, 43, 60) :
            Windows.UI.Color.FromArgb(241, 232, 241, 252));
        _rule.Background = _reading.Foreground;
        _rule.Opacity = .5;
        _rule.Height = _bottom - Top;
        Canvas.SetTop(_rule, Top);
        Canvas.SetLeft(_rule, X(i));
        _overlay.Visibility = Visibility.Visible;
        _tip.Measure(new(ActualWidth, ActualHeight));
        Canvas.SetTop(_tip, Top);
        Canvas.SetLeft(_tip, Math.Max(0, x + _tip.DesiredSize.Width + 12 < _right
            ? X(i) + 10 : X(i) - _tip.DesiredSize.Width - 10));
    }
}
