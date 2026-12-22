using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Rendering;
using OriginalCircuit.Eda.Rendering.Raster;
using SkiaSharp;

namespace FluentUartAssist.Drawings;

// Adapt the reader's render calls without changing any source strings or sheet fonts.
internal sealed class DrawingContext(SKCanvas canvas) : IRenderContext, IDisposable
{
    private readonly SkiaRenderContext _skia = new(canvas);
    public uint? Ink { get; set; }
    public bool Silk { get; set; }
    public Action<SKRect>? TextBounds { get; init; }
    public void Dispose() => _skia.Dispose();

    private static string Font(string text, string family)
    {
        if (string.IsNullOrEmpty(text) || text.AsSpan().IndexOfAnyExceptInRange((char)0, (char)127) < 0) return family;
        if (text.AsSpan().IndexOfAnyInRange((char)0, (char)31) >= 0)
            text = string.Concat(text.Where(c => !char.IsControl(c)));
        using var original = SKTypeface.FromFamilyName(family);
        if (original.ContainsGlyphs(text)) return family;
        // Skia DrawText uses a single typeface. Select a face covering the complete
        // label (including Latin units) for both layout and rendering.
        foreach (string name in new[] { "Microsoft YaHei", "SimSun", "Microsoft JhengHei", "Segoe UI Symbol" })
        {
            using var candidate = SKTypeface.FromFamilyName(name);
            if (candidate.ContainsGlyphs(text)) return candidate.FamilyName;
        }
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii || original.ContainsGlyph(rune.Value)) continue;
            using var match = SKFontManager.Default.MatchCharacter(rune.Value);
            if (match != null && match.ContainsGlyphs(text)) return match.FamilyName;
            break;
        }
        return family;
    }

    private static TextRenderOptions Resolve(string text, TextRenderOptions options)
    {
        var family = Font(text, options.FontFamily);
        return family == options.FontFamily ? options : options with { FontFamily = family };
    }

    public void DrawText(string text, double x, double y, double fontSize, uint color, string fontFamily = "Arial") =>
        _skia.DrawText(text, x, y, fontSize, Ink ?? color, Font(text, fontFamily));
    public void DrawText(string text, double x, double y, double fontSize, uint color, TextRenderOptions options)
    {
        options = Resolve(text, options);
        if (TextBounds != null)
        {
            // Capture the renderer's own fonts, alignment and rotation for hit testing.
            var size = _skia.MeasureText(text, fontSize, options);
            double left = x - size.Width * (options.HorizontalAlignment switch
                { TextHAlign.Center => .5, TextHAlign.Right => 1, _ => 0 });
            double top = y - size.Height * (options.VerticalAlignment switch
                { TextVAlign.Middle => .5, TextVAlign.Top => 0, _ => 1 });
            TextBounds(canvas.TotalMatrix.MapRect(SKRect.Create((float)left, (float)top, (float)size.Width, (float)size.Height)));
        }
        // Inverted labels use the opposite (copper) ink inside a silk rectangle.
        // Knock the letters out of the independent silk layer.
        if (Silk && color is 0xffff0000 or 0xff0000ff)
        {
            using var erase = new SKPaint { BlendMode = SKBlendMode.DstOut };
            canvas.SaveLayer(erase);
            _skia.DrawText(text, x, y, fontSize, color, options);
            canvas.Restore();
            return;
        }
        _skia.DrawText(text, x, y, fontSize, Ink ?? color, options);
    }
    public TextMetrics MeasureText(string text, double fontSize, TextRenderOptions? options = null) =>
        _skia.MeasureText(text, fontSize, Resolve(text, options ?? new()));

    public void Clear(uint argbColor) =>
        _skia.Clear(argbColor);
    public void DrawLine(double x1, double y1, double x2, double y2, uint color, double width, LineStyle style = LineStyle.Solid) =>
        _skia.DrawLine(x1, y1, x2, y2, Ink ?? color, width, style);
    public void DrawArc(double cx, double cy, double rx, double ry, double startAngle, double sweepAngle, uint color, double width) =>
        _skia.DrawArc(cx, cy, rx, ry, startAngle, sweepAngle, Ink ?? color, width);
    public void DrawRectangle(double x, double y, double width, double height, uint color, double lineWidth) =>
        _skia.DrawRectangle(x, y, width, height, Ink ?? color, lineWidth);
    public void FillRectangle(double x, double y, double width, double height, uint color) =>
        _skia.FillRectangle(x, y, width, height, Ink ?? color);
    public void DrawRoundedRectangle(double x, double y, double width, double height, double cornerRadiusX, double cornerRadiusY, uint color, double lineWidth) =>
        _skia.DrawRoundedRectangle(x, y, width, height, cornerRadiusX, cornerRadiusY, Ink ?? color, lineWidth);
    public void FillRoundedRectangle(double x, double y, double width, double height, double cornerRadius, uint color) =>
        _skia.FillRoundedRectangle(x, y, width, height, cornerRadius, Ink ?? color);
    public void DrawEllipse(double cx, double cy, double rx, double ry, uint color, double width) =>
        _skia.DrawEllipse(cx, cy, rx, ry, Ink ?? color, width);
    public void FillEllipse(double cx, double cy, double rx, double ry, uint color) =>
        _skia.FillEllipse(cx, cy, rx, ry, Ink ?? color);
    public void DrawPolygon(ReadOnlySpan<double> xPoints, ReadOnlySpan<double> yPoints, uint color, double width) =>
        _skia.DrawPolygon(xPoints, yPoints, Ink ?? color, width);
    public void FillPolygon(ReadOnlySpan<double> xPoints, ReadOnlySpan<double> yPoints, uint color)
    {
        // The document renderer emits an unconditional black substrate before the silk layer.
        if (Ink == null || color != 0xff000000) _skia.FillPolygon(xPoints, yPoints, Ink ?? color);
    }
    public void FillContours(IReadOnlyList<(double[] X, double[] Y)> contours, uint color) =>
        _skia.FillContours(contours, Ink ?? color);
    public void DrawPolyline(ReadOnlySpan<double> xPoints, ReadOnlySpan<double> yPoints, uint color, double width, LineStyle style = LineStyle.Solid) =>
        _skia.DrawPolyline(xPoints, yPoints, Ink ?? color, width, style);
    public void DrawBezier(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3, uint color, double width) =>
        _skia.DrawBezier(x0, y0, x1, y1, x2, y2, x3, y3, Ink ?? color, width);
    public void FillPie(double cx, double cy, double rx, double ry, double startAngle, double sweepAngle, uint color) =>
        _skia.FillPie(cx, cy, rx, ry, startAngle, sweepAngle, Ink ?? color);
    public void DrawPie(double cx, double cy, double rx, double ry, double startAngle, double sweepAngle, uint color, double lineWidth) =>
        _skia.DrawPie(cx, cy, rx, ry, startAngle, sweepAngle, Ink ?? color, lineWidth);
    public void DrawImage(ReadOnlySpan<byte> imageData, double x, double y, double width, double height) =>
        _skia.DrawImage(imageData, x, y, width, height);
    public void SetClipRect(double x, double y, double w, double h) =>
        _skia.SetClipRect(x, y, w, h);
    public void SetClipPath(IReadOnlyList<(double[] X, double[] Y)> contours) =>
        _skia.SetClipPath(contours);
    public void ResetClip() =>
        _skia.ResetClip();
    public void SaveState() =>
        _skia.SaveState();
    public void RestoreState() =>
        _skia.RestoreState();
    public void BeginGroup(string id) =>
        _skia.BeginGroup(id);
    public void EndGroup() =>
        _skia.EndGroup();
    public void Translate(double dx, double dy) =>
        _skia.Translate(dx, dy);
    public void Rotate(double angleDegrees) =>
        _skia.Rotate(angleDegrees);
    public void Scale(double sx, double sy) =>
        _skia.Scale(sx, sy);
}
