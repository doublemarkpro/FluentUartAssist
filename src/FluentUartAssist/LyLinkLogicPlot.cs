using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;

namespace FluentUartAssist;

/// <summary>Four fixed probe pins. All coordinates and markers stay in the original sample domain.</summary>
internal sealed partial class LyLinkLogicPlot : Grid
{
    private const float Gutter = 110, Top = 26;
    private readonly Image bitmap = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly LogicCapture data;
    private readonly LyLinkLogicStats[] stats;
    private readonly bool dark;
    private XamlRoot? root;
    private SKBitmap? target;
    private double scale;
    private LogicViewport window, dragOrigin;
    private long a, b;
    private int active;
    private double? down;
    private bool moved;
    private LogicFrame[] frames = [];
    private long[] prefixEnd = [];
    internal void SetFrames(LogicFrame[] visible)
    {
        frames = visible;
        prefixEnd = new long[visible.Length];
        long max = 0;
        for (int i = 0; i < visible.Length; i++) prefixEnd[i] = max = Math.Max(max, visible[i].End);
        Draw();
    }
    internal Action<LogicViewport, long, long, int>? Changed { get; set; }

    public LyLinkLogicPlot(LogicCapture wave, bool darkMode)
    {
        data = wave;
        dark = darkMode;
        window = new(0, wave.Count);
        stats = wave.Channels.Select(ch => LyLinkLogic.Measure(wave, ch.Id)).ToArray();
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Children.Add(new Canvas { IsHitTestVisible = false, Children = { bitmap } });
        SizeChanged += (_, _) => Draw();
        Loaded += (_, _) =>
        {
            root = XamlRoot;
            if (root != null) root.Changed += OnRootChanged;
            Draw();
        };
        Unloaded += (_, _) =>
        {
            if (root != null) root.Changed -= OnRootChanged;
            root = null;
            down = null;
            bitmap.Source = null;
            target?.Dispose();
            target = null;
        };
        PointerWheelChanged += (_, e) =>
        {
            var p = e.GetCurrentPoint(this);
            if (p.Position.X < Gutter || p.Properties.IsHorizontalMouseWheel) return;
            Update(window.Zoom(data.Count, Fraction(p.Position.X), p.Properties.MouseWheelDelta), a, b, active);
            e.Handled = true;
        };
        PointerPressed += (_, e) =>
        {
            var p = e.GetCurrentPoint(this);
            if (p.Position.X < Gutter || !p.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
            down = p.Position.X;
            dragOrigin = window;
            moved = false;
            e.Handled = true;
        };
        PointerMoved += MovePointer;
        PointerReleased += (_, e) =>
        {
            if (!down.HasValue) return;
            down = null;
            ReleasePointerCapture(e.Pointer);
            if (!moved)
            {
                var p = e.GetCurrentPoint(this).Position;
                int pin = Math.Clamp((int)((p.Y - Top) / Math.Max(1, Lane)), 0, 3);
                long sample = Math.Clamp(window.Left + (long)Math.Round(Fraction(p.X) * window.Width),
                    window.Left, window.Right - 1);
                long snapped = window.Snap(sample, 4 * window.Width / PlotWidth, new[] { data.Channel(pin) });
                if (snapped >= window.Right) snapped = sample;
                Update(window, active == 0 ? snapped : a, active == 1 ? snapped : b, 1 - active);
            }
            e.Handled = true;
        };
        PointerCanceled += (_, _) => down = null;
        PointerCaptureLost += (_, _) => down = null;
    }

    private float PlotWidth => Math.Max(1, (float)ActualWidth - Gutter - 10);
    private float Lane => ((float)ActualHeight - Top - 26) / 4;
    private double Fraction(double x) => Math.Clamp((x - Gutter) / PlotWidth, 0, 1);
    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale != scale) Draw();
    }

    private void MovePointer(object sender, PointerRoutedEventArgs e)
    {
        if (down is not double start) return;
        double delta = e.GetCurrentPoint(this).Position.X - start;
        if (!moved && Math.Abs(delta) < 4) return;
        moved = true;
        Update(LogicViewport.Fit(data.Count, dragOrigin.Left + dragOrigin.Width * (.5 - delta / PlotWidth),
            dragOrigin.Width), a, b, active);
        e.Handled = true;
    }

    public void Update(LogicViewport view, long first, long second, int marker)
    {
        window = view;
        a = first;
        b = second;
        active = marker;
        Draw();
        Changed?.Invoke(window, a, b, active);
    }

    internal static string Hz(double hz) => hz switch
    {
        >= 1e6 => $"{hz / 1e6:0.###} MHz",
        >= 1e3 => $"{hz / 1e3:0.###} kHz",
        _ => $"{hz:0.###} Hz"
    };

    private void Draw()
    {
        if (root == null || ActualWidth < 240 || Lane < 32) return;
        scale = root.RasterizationScale;
        float w = (float)ActualWidth, h = (float)ActualHeight;
        float dpi = (float)Math.Min(scale, Math.Sqrt(5_000_000 / (w * h)));
        int width = (int)Math.Ceiling(w * dpi), height = (int)Math.Ceiling(h * dpi);
        if (target == null || target.Width != width || target.Height != height)
        {
            target?.Dispose();
            target = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        }
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(dpi);
        float bottom = Top + 4 * Lane, right = Gutter + PlotWidth;
        SKColor Color(string rgb) => new(0xff000000u | Convert.ToUInt32(rgb, 16));
        var muted = Color(dark ? "ABBBD0" : "56687D");
        using var grid = new SKPaint { Color = muted.WithAlpha(45), StrokeWidth = 1 / dpi };
        using var text = new SKPaint { Color = muted, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 11.5f);
        float X(long i) => Gutter + (float)((i - window.Left) * (double)PlotWidth / window.Width);
        int divisions = Math.Clamp((int)(PlotWidth / 102), 1, 10);
        for (int i = 0; i <= divisions; i++)
        {
            long sample = window.Left + window.Width * i / divisions;
            float x = X(sample);
            canvas.DrawLine(x, Top, x, bottom, grid);
            var align = i == divisions ? SKTextAlign.Right : i == 0 ? SKTextAlign.Left : SKTextAlign.Center;
            canvas.DrawText(LogicPulse.Duration(sample, data.Rate), x, bottom + 18, align, font, text);
        }
        using var shade = new SKPaint { Color = Color(dark ? "83BBFF" : "1174D9").WithAlpha(24) };
        float x1 = Math.Clamp(X(Math.Min(a, b)), Gutter, right);
        float x2 = Math.Clamp(X(Math.Max(a, b)), Gutter, right);
        canvas.DrawRect(x1, Top, x2 - x1, 4 * Lane, shade);

        int columns = (int)Math.Ceiling(PlotWidth * dpi), rows = Math.Max(6, (int)(Lane * .56 * dpi));
        using var signal = new SKBitmap(columns, rows, SKColorType.Bgra8888, SKAlphaType.Premul);
        for (int i = 0; i < 4; i++)
        {
            float y = Top + i * Lane;
            canvas.DrawLine(0, y, right, y, grid);
            var channel = data.Channel(i);
            var info = stats[i];
            text.Color = Color(LyLinkWatchPlot.ColorHex(i, dark));
            font.Size = 13;
            canvas.DrawText($"CH{i}   {channel.Name}", 2, y + Lane * .36f, SKTextAlign.Left, font, text);
            int stroke = Math.Max(1, (int)Math.Round(1.6 * dpi));
            window.DrawSignal(channel, MemoryMarshal.Cast<byte, uint>(signal.GetPixelSpan()), columns, stroke, (uint)text.Color);
            signal.NotifyPixelsChanged();
            canvas.DrawBitmap(signal, new SKRect(Gutter, y + Lane * .22f, right, y + Lane * .78f));
            text.Color = muted;
            font.Size = 10.5f;
            string freq = info.Frequency is double f ? Hz(f) : "—";
            canvas.DrawText($"{info.Duty:0.#}%   {freq}", 2, y + Lane * .74f, SKTextAlign.Left, font, text);
        }
        // Search by prefix end so a frame straddling the left edge is still visible.
        if (frames.Length > 0)
        {
            int first = Array.BinarySearch(prefixEnd, window.Left + 1);
            if (first < 0) first = ~first;
            while (first > 0 && prefixEnd[first - 1] > window.Left) first--;
            using var chip = new SKPaint { IsAntialias = true };
            float[] until = [Gutter, Gutter, Gutter, Gutter];
            font.Size = 10;
            for (int i = first; i < frames.Length && frames[i].Start < window.Right; i++)
            {
                var frame = frames[i];
                int pin = frame.Channel;
                float top = Top + pin * Lane + 1;
                float x = Math.Max(Gutter, X(frame.Start));
                float end = Math.Min(right, X(frame.End));
                if (pin is < 0 or > 3 || x < until[pin] || end - x < 2) continue;
                var tint = Color(frame.Status == "正常" ? LyLinkWatchPlot.ColorHex(pin, dark) : dark ? "FF9188" : "B42318");
                text.Color = tint;
                chip.Color = tint.WithAlpha(44);
                string name = frame.Bus == "I²C" ? $"0x{frame.Symbols[0].Value >> 1:X2}" : frame.Bus;
                string caption = name + " " + string.Join(" ", frame.Symbols.Take(5).Select(z => z.Value.ToString("X2")));
                if (frame.Symbols.Length > 5) caption += "…";
                if (end - x < font.MeasureText(caption) + 8) caption = name;
                if (end - x >= font.MeasureText(caption) + 8)
                {
                    canvas.DrawRoundRect(SKRect.Create(x, top, end - x, 14), 3, 3, chip);
                    canvas.DrawText(caption, x + 4, top + 11, SKTextAlign.Left, font, text);
                }
                else canvas.DrawLine(x, top + 5, end, top + 5, text);
                until[pin] = end + 2;
            }
        }
        canvas.DrawLine(0, bottom, right, bottom, grid);
        font.Size = 12.5f;
        void Marker(long sample, string label, string rgb, bool low = false)
        {
            if (sample < window.Left || sample >= window.Right) return;
            float x = X(sample);
            using var pen = new SKPaint { Color = Color(rgb), StrokeWidth = 1.5f };
            canvas.DrawLine(x, low ? Top + 15 : Top - 5, x, bottom, pen);
            text.Color = pen.Color;
            canvas.DrawText(label, x, low ? Top + 12 : Top - 9, SKTextAlign.Center, font, text);
        }
        if (data.TriggerSample is long trigger) Marker(trigger, "T", dark ? "FFCE79" : "A35D00", true);
        bool overlap = Math.Abs(X(a) - X(b)) < 14 && a >= window.Left && a < window.Right && b >= window.Left && b < window.Right;
        Marker(a, overlap ? "A·B" : "A", dark ? "86C4FF" : "086CCE");
        Marker(b, overlap ? "" : "B", dark ? "FF97BE" : "BA265B");
        if (bitmap.Source is not WriteableBitmap image || image.PixelWidth != width || image.PixelHeight != height)
            bitmap.Source = image = new WriteableBitmap(width, height);
        bitmap.Width = w;
        bitmap.Height = h;
        using (var stream = image.PixelBuffer.AsStream()) stream.Write(target.GetPixelSpan());
        image.Invalidate();
    }
}
