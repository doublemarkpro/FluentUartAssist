using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using System.Runtime.InteropServices.WindowsRuntime;

namespace FluentUartAssist;

/// <summary>One lane per task ID. The plot and cursors use the MCU microsecond axis.</summary>
internal sealed partial class LyLinkRtosPlot : Grid
{
    readonly Image surface = new() { Stretch = Stretch.Fill };
    readonly Border pointer = new() { Width = 1 };
    readonly TextBlock label = new() { FontSize = 12 };
    readonly Border hint = new() { Padding = new(8, 5, 8, 5), CornerRadius = new(5) };
    readonly Canvas overlay = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    XamlRoot? root;
    SKBitmap? bitmap;
    double dpi;
    float left, right, bottom;
    const float Top = 12;
    LyLinkRtosWindow? view;
    LyLinkRtosUsage[] tasks = [];
    bool dark, canMeasure;
    long? a, b;
    public Action<string>? Measurement { get; set; }

    public LyLinkRtosPlot()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        hint.Child = label;
        overlay.Children.Add(pointer);
        overlay.Children.Add(hint);
        Children.Add(new Canvas { IsHitTestVisible = false, Children = { surface, overlay } });
        Loaded += (_, _) =>
        {
            root = XamlRoot;
            if (root != null) root.Changed += CheckScale;
            Draw();
        };
        Unloaded += (_, _) =>
        {
            if (root != null) root.Changed -= CheckScale;
            root = null;
            bitmap?.Dispose();
            bitmap = null;
            surface.Source = null;
        };
        SizeChanged += (_, _) => Draw();
        PointerMoved += (_, e) => Read(e.GetCurrentPoint(this).Position.X);
        PointerExited += (_, _) => overlay.Visibility = Visibility.Collapsed;
        PointerCanceled += (_, _) => overlay.Visibility = Visibility.Collapsed;
        Tapped += (_, e) =>
        {
            if (!canMeasure || view == null || !Time(e.GetPosition(this).X, out long point)) return;
            if (a is not long start || b.HasValue)
            {
                a = point;
                b = null;
                Measurement?.Invoke($"A  {point:N0} µs   ·   再点一次放置 B 游标");
            }
            else
            {
                b = point;
                var duration = view.Measure(start, point);
                Measurement?.Invoke($"A  {start:N0} µs    B  {point:N0} µs    Δ {duration.Elapsed:N0} µs    其中缺失 {duration.Unknown:N0} µs");
            }
            Draw();
        };
    }

    void CheckScale(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (dpi != sender.RasterizationScale) Draw();
    }

    public void Update(LyLinkRtosWindow current, LyLinkRtosUsage[] lanes, bool darkMode, bool stopped)
    {
        if (view?.StartUs != current.StartUs || view.EndUs != current.EndUs || view.Segment != current.Segment || !stopped)
            a = b = null;
        view = current;
        tasks = lanes;
        dark = darkMode;
        canMeasure = stopped;
        Height = 50 + Math.Max(2, tasks.Length) * 34;
        Draw();
    }

    float X(long time) => left + (float)((right - left) * (double)(time - view!.StartUs) / Math.Max(1, view.WidthUs));

    bool Time(double x, out long point)
    {
        point = 0;
        if (view == null || x < left || x > right || right <= left || view.WidthUs <= 0) return false;
        point = view.StartUs + (long)Math.Round((x - left) / (right - left) * view.WidthUs);
        return true;
    }

    static string Abbreviate(long microseconds) => microseconds switch
    {
        >= 1000000 => $"{microseconds / 1000000d:0.###} s",
        >= 1000 => $"{microseconds / 1000d:0.###} ms",
        _ => $"{microseconds} us"
    };

    void Draw()
    {
        if (root == null || view == null) return;
        overlay.Visibility = Visibility.Collapsed;
        float w = (float)ActualWidth, h = (float)ActualHeight;
        left = Math.Clamp(w * .21f, 94, 168);
        right = w - 10;
        bottom = h - 30;
        if (w < 180 || bottom < 35) { surface.Source = null; return; }
        dpi = root.RasterizationScale;
        float scale = (float)Math.Min(dpi, Math.Sqrt(5000000 / (w * h)));
        int width = (int)Math.Ceiling(w * scale), height = (int)Math.Ceiling(h * scale);
        if (bitmap == null || bitmap.Width != width || bitmap.Height != height)
        {
            bitmap?.Dispose();
            bitmap = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        }
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale);
        using var grid = new SKPaint { Color = dark ? new(220, 234, 255, 39) : new(40, 72, 120, 36), StrokeWidth = 1 / scale };
        using var text = new SKPaint { Color = dark ? new(196, 204, 224) : new(80, 95, 120), IsAntialias = true };
        using var paint = new SKPaint { IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 12);
        int count = Math.Max(1, tasks.Length);
        float heightPerLane = (bottom - Top) / count;
        var lanes = new Dictionary<uint, (int Index, SKColor Color)>();
        for (int i = 0; i < tasks.Length; i++)
        {
            var task = tasks[i];
            var color = new SKColor(0xff000000u | Convert.ToUInt32(LyLinkWatchPlot.ColorHex((int)(task.Id & 7), dark), 16));
            lanes[task.Id] = (i, color);
            paint.Color = color;
            float y = Top + heightPerLane * (i + .5f);
            canvas.DrawCircle(6, y, 3.5f, paint);
            canvas.Save();
            canvas.ClipRect(new SKRect(13, Top, left - 7, bottom));
            canvas.DrawText($"#{task.Id}  {task.Name}", 15, y + 4, SKTextAlign.Left, font, text);
            canvas.Restore();
        }
        for (int i = 0; i <= count; i++)
        {
            float y = Top + i * heightPerLane;
            canvas.DrawLine(left, y, right, y, grid);
        }
        int columns = Math.Clamp((int)((right - left) / 111), 1, 8);
        for (int i = 0; i <= columns; i++)
        {
            float x = left + (right - left) * i / columns;
            canvas.DrawLine(x, Top, x, bottom, grid);
            long t = view.WidthUs * i / columns;
            canvas.DrawText(i == 0 ? "0" : "+" + Abbreviate(t), x, bottom + 19,
                i == 0 ? SKTextAlign.Left : i == columns ? SKTextAlign.Right : SKTextAlign.Center, font, text);
        }
        canvas.Save();
        canvas.ClipRect(new SKRect(left, Top, right + 1, bottom));
        using var shade = new SKPaint { Color = dark ? new(255, 192, 68, 66) : new(231, 153, 13, 66) };
        using var hatch = new SKPaint { Color = dark ? new(255, 201, 92, 133) : new(169, 93, 0, 123), StrokeWidth = 1 };
        foreach (var row in view.Rows)
        {
            if (row.IsGap || !lanes.TryGetValue(row.TaskId, out var lane) || row.DurationUs == 0) continue;
            float l = Math.Max(left, X(row.StartUs));
            float r = Math.Min(right, X(row.EndUs));
            float y = Top + heightPerLane * lane.Index;
            paint.Color = lane.Color;
            canvas.DrawRect(l, y + heightPerLane * .2f, Math.Max(1 / scale, r - l), heightPerLane * .6f, paint);
        }
        foreach (var row in view.Rows)
        {
            if (!row.IsGap) continue;
            float l = Math.Max(left, X(row.StartUs));
            float r = Math.Min(right, X(row.EndUs));
            canvas.DrawRect(l, Top, Math.Max(1, r - l), bottom - Top, shade);
            canvas.DrawLine(l, Top, l, bottom, hatch);
            if (r - l < 8) continue;
            canvas.Save();
            canvas.ClipRect(new SKRect(l, Top, r, bottom));
            for (float x = l - (bottom - Top); x <= r; x += 9) canvas.DrawLine(x, bottom, x + bottom - Top, Top, hatch);
            canvas.Restore();
        }
        if (a is long first)
        {
            paint.Color = dark ? new(222, 233, 255) : new(30, 50, 85);
            if (b is long last)
            {
                using var select = new SKPaint { Color = new(59, 134, 238, 42) };
                canvas.DrawRect(Math.Min(X(first), X(last)), Top, Math.Abs(X(last) - X(first)), bottom - Top, select);
                canvas.DrawLine(X(last), Top, X(last), bottom, paint);
            }
            canvas.DrawLine(X(first), Top, X(first), bottom, paint);
        }
        canvas.Restore();
        if (surface.Source is not WriteableBitmap target || target.PixelWidth != width || target.PixelHeight != height)
            surface.Source = target = new WriteableBitmap(width, height);
        surface.Width = w;
        surface.Height = h;
        using (var output = target.PixelBuffer.AsStream()) output.Write(bitmap.GetPixelSpan());
        target.Invalidate();
    }

    void Read(double x)
    {
        overlay.Visibility = Visibility.Collapsed;
        if (view == null || !Time(x, out long time)) return;
        var rows = view.Rows;
        int low = 0, high = rows.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (rows[middle].EndUs <= time) low = middle + 1;
            else high = middle;
        }
        if (low >= rows.Length) return;
        var row = rows[low];
        if (!row.IsGap && !tasks.Any(task => task.Id == row.TaskId)) return;
        label.Text = $"{time:N0} µs  ·  " + (row.IsGap ? "缺失区间" : $"#{row.TaskId} {row.Name}") +
            $"\n{row.StartUs:N0} — {row.EndUs:N0} µs   ·   {row.DurationUs:N0} µs";
        label.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        hint.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 34, 48, 72));
        pointer.Background = hint.Background;
        pointer.Height = bottom - Top;
        Canvas.SetTop(pointer, Top);
        Canvas.SetLeft(pointer, x);
        hint.MaxWidth = Math.Max(100, ActualWidth - 12);
        hint.Measure(new Windows.Foundation.Size(ActualWidth, double.PositiveInfinity));
        Canvas.SetLeft(hint, x + 12 + hint.DesiredSize.Width < right ? x + 12 : Math.Max(3, x - 12 - hint.DesiredSize.Width));
        Canvas.SetTop(hint, Top);
        overlay.Visibility = Visibility.Visible;
    }
}
