using System.Runtime.InteropServices;
using FluentUartAssist.Core;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using OriginalCircuit.Altium.Models.Pcb;
using SkiaSharp;

namespace FluentUartAssist.Drawings;

public enum PourMode { Dimmed, Full, Hidden }

public sealed record DrawingRender(AltiumDrawing Drawing, GerberView View, int Width, int Height,
    double Dpi, bool Light, HashSet<int> Layers, DrawingItem? Selected = null, PourMode Pour = PourMode.Dimmed,
    OutlineSource Outline = OutlineSource.Auto, SurfaceLayers? Surface = null)
{
    public PcbColors Colors { get; init; } = PcbColors.Default;
    public DrawingNet? Highlight { get; init; }
    // Keep red/blue copper and yellow overlay distinguishable from the substrate in either theme.
    private static readonly float[] Palette =
    [
        .78f,.11f,.04f,0,18f/255,
        .13f,.70f,.22f,0,28f/255,
        .09f,.12f,.72f,0,44f/255,
        0,0,0,1,0
    ];

    public static uint Swatch(uint color)
    {
        uint Channel(int i) => (uint)Math.Min(255, Math.Round(Palette[i] * ((color >> 16) & 255)
            + Palette[i + 1] * ((color >> 8) & 255) + Palette[i + 2] * (color & 255) + Palette[i + 4] * 255));
        return 0xff000000 | Channel(0) << 16 | Channel(5) << 8 | Channel(10);
    }

    public byte[] Pixels(CancellationToken token) => Pixels(token, null);

    public byte[] Pixels(CancellationToken token, byte[]? destination)
    {
        using var bitmap = Paint(token);
        var bytes = destination ?? new byte[bitmap.ByteCount];
        if (bytes.Length < bitmap.ByteCount) throw new ArgumentException("Pixel buffer is too small.", nameof(destination));
        Marshal.Copy(bitmap.GetPixels(), bytes, 0, bitmap.ByteCount);
        return bytes;
    }

    public void Export(string path)
    {
        using var bitmap = Paint(CancellationToken.None);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Create(temp)) png.SaveTo(file);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private SKPath OutlinePath(BoardOutline? outline, CoordTransform transform)
    {
        var path = new SKPath();
        if (outline is not { Closed: true }) return path;
        foreach (var p in outline.Points)
        {
            float x = (float)((p.X - View.Center.X) * View.Scale + transform.ScreenWidth/2);
            float y = (float)((View.Center.Y - p.Y) * View.Scale + transform.ScreenHeight/2);
            if (path.IsEmpty) path.MoveTo(x,y);
            else path.LineTo(x,y);
        }
        path.Close();
        return path;
    }

    private SKBitmap Paint(CancellationToken token)
    {
        Drawing.RenderGate.Wait(token);
        try
        {
            var bitmap = new SKBitmap(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            try
            {
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(Light ? SKColors.White : new SKColor(0xff0c192b));
                canvas.Scale((float)Dpi);
                canvas.Save();
                canvas.Translate((float)View.Origin.X, (float)View.Origin.Y);
                if (View.Mirror) canvas.Scale(-1, 1);
                canvas.RotateDegrees(View.Turns * 90);
                if (View.Back) canvas.Scale(-1, 1);
                // Draw in viewport coordinates at the final scale so zooming never magnifies a cached bitmap.
                var transform = new CoordTransform
                {
                    CenterX = View.Center.X * Coord.UnitsPerMm,
                    CenterY = View.Center.Y * Coord.UnitsPerMm,
                    ScreenWidth = Width / Dpi, ScreenHeight = Height / Dpi,
                    Scale = View.Scale / Coord.UnitsPerMm
                };
                canvas.Translate((float)(-transform.ScreenWidth / 2), (float)(-transform.ScreenHeight / 2));
                using var context = new DrawingContext(canvas);
                if (Drawing.Board is { } board)
                {
                    var outline = Drawing.Outline(Outline);
                    using var path = OutlinePath(outline, transform);
                    if (Surface is { } layers && outline is { Closed: true } && board.EmbeddedBoards.Count == 0)
                        Drawing.Surface!.Paint(canvas, context, transform, path, View.Back, layers, Colors, token);
                    else
                        PaintLayers(board, canvas, context, transform, path, outline, token);
                    if (Highlight != null)
                        Drawing.Surface!.Highlight(Highlight, canvas, context, transform, path, View.Back, token);
                    if (outline is { Closed: true })
                    {
                        // A contrasting edge above the copper stays legible on both paper colours.
                        using var pen = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
                            StrokeJoin = SKStrokeJoin.Round, StrokeWidth = 2.8f, Color = new SKColor(0xff064555) };
                        canvas.DrawPath(path, pen);
                        pen.StrokeWidth = 1.35f;
                        pen.Color = new SKColor(0xff50e4d6);
                        canvas.DrawPath(path, pen);
                    }
                }
                else if (Drawing.Sheet is { } sheet)
                {
                    // Schematic text and symbol colours assume white paper even in a dark workspace.
                    var rect = sheet.SheetInfo.SheetRect;
                    var (left, bottom) = transform.WorldToScreen(rect.Min);
                    var (right, top) = transform.WorldToScreen(rect.Max);
                    using var paper = new SKPaint { Color = SKColors.White };
                    canvas.DrawRect(new SKRect((float)left, (float)top, (float)right, (float)bottom), paper);
                    Drawing.DrawSheet(canvas, transform, token);
                }
                token.ThrowIfCancellationRequested();
                canvas.Restore();
                if (Selected is { } item)
                {
                    var p = View.Screen(item.Point);
                    using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 5, Color = SKColors.White };
                    canvas.DrawCircle((float)p.X,(float)p.Y,14,ring);
                    ring.Color = new SKColor(0xff008bdb);
                    ring.StrokeWidth = 2.5f;
                    canvas.DrawCircle((float)p.X,(float)p.Y,14,ring);
                }
                return bitmap;
            }
            catch { bitmap.Dispose(); throw; }
        }
        finally { Drawing.RenderGate.Release(); }
    }

    private void PaintLayers(PcbDocument board, SKCanvas canvas, DrawingContext context, CoordTransform transform,
        SKPath path, BoardOutline? outline, CancellationToken token)
    {
        using var filter = SKColorFilter.CreateColorMatrix(Palette);
        using var paint = new SKPaint { ColorFilter = filter };
        canvas.SaveLayer(paint);
        var renderer = new PcbComponentRenderer(transform)
        {
            ViewSide = PcbViewSide.Both,
            LayerFilter = id => Layers.Contains(id) || outline is { Closed: false } && outline.Layer == id
        };
        void DrawBoard()
        {
            if (outline == null || outline.Source == OutlineSource.BoardShape)
            {
                renderer.Render(board, context);
                return;
            }
            // The upstream renderer fills Board6 regardless of layer visibility. Suppress
            // that substrate only for this locked pass and use the selected perimeter.
            var parameters = board.BoardParameters;
            try
            {
                board.BoardParameters = null;
                if (outline.Closed)
                {
                    using var substrate = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                    canvas.DrawPath(path, substrate);
                }
                renderer.Render(board, context);
            }
            finally { board.BoardParameters = parameters; }
        }
        bool separate = Pour != PourMode.Full && Drawing.Pours.Any(p => Layers.Contains(p.Layer));
        if (!separate || Pour != PourMode.Hidden) DrawBoard();
        if (separate)
        {
            token.ThrowIfCancellationRequested();
            // The library filters by layer only. Under the document's render lock, mask
            // poured regions for a second pass while retaining tracks, pads and cutouts.
            using var mix = new SKPaint { Color = SKColors.White.WithAlpha(Pour == PourMode.Hidden ? (byte)255 : (byte)185) };
            canvas.SaveLayer(mix);
            try
            {
                foreach (var (region, _) in Drawing.Pours) region.Layer = -1;
                DrawBoard();
            }
            finally
            {
                foreach (var (region, layer) in Drawing.Pours) region.Layer = layer;
                canvas.Restore();
            }
        }
        canvas.Restore();
    }
}
