using System.Globalization;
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

/// <summary>Time-based variable traces. Independent mode splits the plot into aligned lanes.
/// The caller supplies the visible channels and chooses live or frozen history.</summary>
internal sealed partial class LyLinkWatchPlot : Grid
{
    private static readonly string[] Light = ["0669C8", "087D5B", "AC5100", "7941BC", "B72561", "007489", "665E00", "A03728"];
    private static readonly string[] Dark = ["77C0FF", "68DDAC", "FFB267", "CCA3FF", "FF8FBB", "65DDE9", "E0DA72", "FF9286"];
    public static string ColorHex(int channel, bool dark) => (dark ? Dark : Light)[channel & 7];

    private sealed class Track
    {
        public readonly List<LyLinkWatchPoint> Data = [];
        public SKColor Color;
        public LyLinkWatchScale Scale;
        public float Top, Bottom;
        public float Y(double value) => Bottom - (float)Scale.Fraction(value) * (Bottom - Top);
    }

    private readonly SortedDictionary<int, Track> _tracks = [];
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly TextBlock _status = new()
    {
        Text = "等待变量采样", FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Canvas _cursor = new() { Visibility = Visibility.Collapsed };
    private readonly Line _rule = new() { StrokeThickness = 1, Opacity = .75 };
    private readonly Ellipse _dot = new() { Width = 10, Height = 10, StrokeThickness = 2.5 };
    private readonly TextBlock _name = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _reading = new()
    {
        FontFamily = new("Consolas"), FontSize = 13, TextWrapping = TextWrapping.Wrap
    };
    private readonly Border _tip = new()
    {
        Padding = new(10, 7, 10, 7), BorderThickness = new(1), CornerRadius = new(6)
    };

    private const float Left = 87, Top = 12;
    private bool _dark, _independent;
    private int _seconds = 10;
    private LyLinkWatchFormat _format;
    private double _start;
    private float _right, _bottom;
    private Point? _pointer;
    private XamlRoot? _root;
    private double _scale;
    private SKBitmap? _surface;

    public LyLinkWatchPlot()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _tip.Child = new StackPanel { Spacing = 3, Children = { _name, _reading } };
        _cursor.Children.Add(_rule);
        _cursor.Children.Add(_dot);
        _cursor.Children.Add(_tip);
        Children.Add(new Canvas { IsHitTestVisible = false, Children = { _image, _cursor } });
        Children.Add(_status);
        SizeChanged += (_, _) => Draw();
        Loaded += (_, _) =>
        {
            _root = XamlRoot;
            if (_root != null) _root.Changed += RootChanged;
            Draw();
        };
        Unloaded += (_, _) =>
        {
            if (_root != null) _root.Changed -= RootChanged;
            _root = null;
            HideCursor();
            _image.Source = null;
            _surface?.Dispose();
            _surface = null;
        };
        PointerMoved += (_, e) => { _pointer = e.GetCurrentPoint(this).Position; ReadCursor(); };
        PointerExited += (_, _) => HideCursor();
        PointerCanceled += (_, _) => HideCursor();
    }

    private void RootChanged(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (_scale != root.RasterizationScale) Draw();
    }

    public void Update(IReadOnlyList<LyLinkWatchPoint> points, int seconds, bool independent, bool dark,
        double? requestedStart, int hiddenChannels, LyLinkWatchFormat format)
    {
        _seconds = Math.Max(1, seconds);
        _format = format;
        _start = LyLinkSeries.WindowStart(points, _seconds, requestedStart);
        int end = LyLinkSeries.WindowEnd(points, _seconds, _start);
        _independent = independent;
        _dark = dark;
        // The live ring can advance between pointer events. Retain the exact readings used for this image.
        foreach (var track in _tracks.Values) track.Data.Clear();
        for (int i = LyLinkSeries.LowerBound(points, _start); i < end; i++)
        {
            var p = points[i];
            if ((hiddenChannels & (1 << p.Channel)) != 0) continue;
            if (!_tracks.TryGetValue(p.Channel, out var track)) _tracks.Add(p.Channel, track = new());
            if (track.Data.Count > 0)
            {
                var previous = track.Data[^1];
                if (p.Address != previous.Address || p.Type != previous.Type || p.Name != previous.Name)
                    p = p with { Gap = true };
            }
            track.Data.Add(p);
        }
        foreach (int id in _tracks.Where(t => t.Value.Data.Count == 0).Select(t => t.Key).ToArray())
            _tracks.Remove(id);
        Draw();
    }

    private float X(double seconds) => Left + (float)((seconds - _start) / _seconds) * (_right - Left);

    private void Draw()
    {
        if (_root == null) return;
        _scale = _root.RasterizationScale;
        _cursor.Visibility = Visibility.Collapsed;
        float w = (float)ActualWidth, h = (float)ActualHeight;
        _bottom = h - 28;
        _right = w - 12;
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var (channel, track) in _tracks)
        {
            track.Color = new SKColor(0xFF000000u | Convert.ToUInt32(ColorHex(channel, _dark), 16));
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            foreach (var point in track.Data)
            {
                if (!double.IsFinite(point.Value)) continue;
                low = Math.Min(low, point.Value);
                high = Math.Max(high, point.Value);
            }
            min = Math.Min(min, low);
            max = Math.Max(max, high);
            track.Scale = new(low, high);
        }
        if (min > max || w < 164 || h < 70)
        {
            _image.Source = null;
            _status.Text = _tracks.Count == 0 ? "等待变量采样" : min > max ? "时间窗内没有有效数值" : "请放大图表";
            _status.Visibility = Visibility.Visible;
            return;
        }
        _status.Visibility = Visibility.Collapsed;
        float dpi = (float)Math.Min(_scale, Math.Sqrt(6_000_000 / (w * h)));
        int width = (int)Math.Ceiling(w * dpi), height = (int)Math.Ceiling(h * dpi);
        if (_surface == null || _surface.Width != width || _surface.Height != height)
        {
            _surface?.Dispose();
            _surface = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        }
        using var canvas = new SKCanvas(_surface);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(dpi);
        using var grid = new SKPaint { Color = _dark ? new(218, 230, 255, 31) : new(53, 85, 127, 29), StrokeWidth = 1 / dpi };
        using var label = new SKPaint { Color = _dark ? new(174, 186, 203) : new(89, 105, 123), IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 11.5f);
        bool split = _independent && _tracks.Count > 1;
        float lane = (_bottom - Top) / (split ? _tracks.Count : 1);
        DrawTime(canvas, font, label, grid);
        int row = 0;
        foreach (var track in _tracks.Values)
        {
            float y = Top + (split ? row * lane : 0);
            float inset = split ? Math.Min(9, lane * .23f) : 3;
            track.Top = y + inset;
            track.Bottom = y + lane - inset;
            if (!split) track.Scale = new(min, max);
            if (split || row == 0) DrawAxis(canvas, font, label, grid, track, split);
            if (track.Scale.Minimum <= track.Scale.Maximum) DrawTrace(canvas, dpi, track);
            row++;
        }
        if (_image.Source is not WriteableBitmap target || target.PixelWidth != width || target.PixelHeight != height)
            _image.Source = target = new WriteableBitmap(width, height);
        _image.Width = w;
        _image.Height = h;
        using (var stream = target.PixelBuffer.AsStream()) stream.Write(_surface.GetPixelSpan());
        target.Invalidate();
        ReadCursor();
    }

    private void DrawTime(SKCanvas canvas, SKFont font, SKPaint label, SKPaint grid)
    {
        float space = font.MeasureText($"{_start + _seconds:0.##} s", label) + 18;
        int count = Math.Clamp((int)((_right - Left) / space), 1, 5);
        for (int i = 0; i <= count; i++)
        {
            double time = _start + _seconds * (double)i / count;
            float x = X(time);
            canvas.DrawLine(x, Top, x, _bottom, grid);
            canvas.DrawText($"{time:0.##} s", x, _bottom + 20, i == count ? SKTextAlign.Right : SKTextAlign.Center, font, label);
        }
    }

    private void DrawAxis(SKCanvas canvas, SKFont font, SKPaint label, SKPaint grid, Track track, bool split)
    {
        if (split) label.Color = track.Color;
        float height = track.Bottom - track.Top;
        var scale = track.Scale;
        int rows = height < 12 || scale.Minimum >= scale.Maximum ? 0 : Math.Clamp((int)(height / 31), 1, 4);
        font.Size = height < 25 ? 10 : 11.5f;
        for (int i = 0; i <= rows; i++)
        {
            double fraction = rows == 0 ? .5 : (double)i / rows;
            float y = track.Bottom - (float)fraction * height;
            canvas.DrawLine(Left, y, _right, y, grid);
            string text = scale.Minimum > scale.Maximum ? "—" :
                scale.Tick(fraction).ToString("G6", CultureInfo.InvariantCulture);
            if (font.MeasureText(text, label) > Left - 9)
                text = scale.Tick(fraction).ToString("G4", CultureInfo.InvariantCulture);
            canvas.DrawText(text, Left - 8, y + 4, SKTextAlign.Right, font, label);
        }
    }

    private void DrawTrace(SKCanvas canvas, float dpi, Track track)
    {
        var data = track.Data;
        using var pen = new SKPaint
        {
            Color = track.Color, IsAntialias = true, StrokeWidth = 1.7f,
            Style = SKPaintStyle.Stroke, StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round
        };
        using var dot = new SKPaint { Color = track.Color, IsAntialias = true };
        using var path = new SKPath();
        int start = -1, last = -1;
        void Append(int index)
        {
            if (index == last) return;
            float x = X(data[index].Seconds), y = track.Y(data[index].Value);
            if (start < 0) { start = index; path.MoveTo(x, y); }
            else path.LineTo(x, y);
            last = index;
        }
        void Finish()
        {
            if (start >= 0 && start == last)
                canvas.DrawCircle(X(data[last].Seconds), track.Y(data[last].Value), 2, dot);
            start = -1;
        }
        // Preserve first, both extrema and last in acquisition order for each physical pixel.
        // End a segment before a gap even if it falls inside the same pixel.
        for (int i = 0; i < data.Count;)
        {
            if (!double.IsFinite(data[i].Value)) { Finish(); i++; continue; }
            if (data[i].Gap) Finish();
            int first = i, low = i, high = i, bucket = (int)(X(data[i].Seconds) * dpi);
            while (++i < data.Count && !data[i].Gap && double.IsFinite(data[i].Value) &&
                   (int)(X(data[i].Seconds) * dpi) == bucket)
            {
                if (data[i].Value < data[low].Value) low = i;
                if (data[i].Value > data[high].Value) high = i;
            }
            Append(first);
            Append(Math.Min(low, high));
            Append(Math.Max(low, high));
            Append(i - 1);
        }
        Finish();
        canvas.DrawPath(path, pen);
        if (last != data.Count - 1) return;
        float x = X(data[last].Seconds), y = track.Y(data[last].Value);
        dot.Color = track.Color.WithAlpha(48);
        canvas.DrawCircle(x, y, 6, dot);
        dot.Color = track.Color;
        canvas.DrawCircle(x, y, 3, dot);
    }

    private void HideCursor()
    {
        _pointer = null;
        _cursor.Visibility = Visibility.Collapsed;
    }

    private void ReadCursor()
    {
        _cursor.Visibility = Visibility.Collapsed;
        if (_image.Source == null || _pointer is not Point p || p.X < Left || p.X > _right ||
            p.Y < Top || p.Y > _bottom) return;
        double interval = _seconds / (double)(_right - Left);
        double time = _start + (p.X - Left) * interval;
        Track? closest = null;
        LyLinkWatchPoint sample = default;
        double distance = double.PositiveInfinity;
        foreach (var track in _tracks.Values)
        {
            int hit = LyLinkSeries.Nearest(track.Data, time, 4 * interval);
            if (hit < 0) continue;
            var point = track.Data[hit];
            double d = Math.Abs(track.Y(point.Value) - p.Y);
            if (d >= distance) continue;
            closest = track;
            sample = point;
            distance = d;
        }
        if (closest == null) return;
        float x = X(sample.Seconds), y = closest.Y(sample.Value);
        var c = closest.Color;
        var ink = new SolidColorBrush(Color.FromArgb(255, c.Red, c.Green, c.Blue));
        _name.Foreground = _dot.Stroke = _rule.Stroke = _tip.BorderBrush = ink;
        _dot.Fill = _tip.Background = new SolidColorBrush(_dark ? Color.FromArgb(255, 34, 36, 41) : Microsoft.UI.Colors.White);
        _reading.Foreground = new SolidColorBrush(_dark ? Microsoft.UI.Colors.White : Color.FromArgb(255, 23, 34, 52));
        _rule.X1 = _rule.X2 = x;
        _rule.Y1 = Top;
        _rule.Y2 = _bottom;
        Canvas.SetLeft(_dot, x - 5);
        Canvas.SetTop(_dot, y - 5);
        _name.Text = $"{sample.Name}    {sample.Seconds:0.######} s";
        _reading.Text = $"{sample.Type}   {sample.Format(_format)}\n0x{sample.Address:X8}   {sample.Hex}";
        _tip.MaxWidth = Math.Min(420, ActualWidth);
        _tip.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        var size = _tip.DesiredSize;
        double tx = x + 12 + size.Width > _right ? x - 12 - size.Width : x + 12;
        Canvas.SetLeft(_tip, Math.Clamp(tx, 0, Math.Max(0, ActualWidth - size.Width)));
        Canvas.SetTop(_tip, Math.Clamp(y - size.Height / 2, 0, Math.Max(0, ActualHeight - size.Height)));
        _cursor.Visibility = Visibility.Visible;
    }
}
