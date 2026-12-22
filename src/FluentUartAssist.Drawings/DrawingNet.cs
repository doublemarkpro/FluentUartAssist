using FluentUartAssist.Core;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using SkiaSharp;

namespace FluentUartAssist.Drawings;

public sealed class DrawingNet
{
    internal DrawingNet(string name) => Name = name;
    public string Name { get; }
    public int PadCount => Pads.Count;
    public int ViaCount => Vias.Count;
    internal List<PcbPad> Pads { get; } = [];
    internal List<PcbVia> Vias { get; } = [];
    internal PcbComponent Routes { get; } = new();
    internal PcbComponent Areas { get; } = new();
}

internal sealed partial class PcbSurface
{
    private readonly Dictionary<ushort, DrawingNet> _nets = [];

    private DrawingNet? Network(ushort index)
    {
        if (index == ushort.MaxValue) return null;
        if (_nets.TryGetValue(index, out var net)) return net;
        var name = _board.GetNetName(index);
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _nets[index] = new(name);
    }

    private static PcbPoint Mm(CoordPoint point) => new(point.X.ToMm(), point.Y.ToMm());

    private static PcbPoint PadOffset(PcbPad pad, bool back)
    {
        int index = back ? 31 : 0;
        return new(Coord.FromRaw(pad.OffsetXFromHoleCenter[index]).ToMm(),
            Coord.FromRaw(pad.OffsetYFromHoleCenter[index]).ToMm());
    }

    // Query the actual pad stack in board coordinates, independent of screen
    // rotation, flips, or mirror. Exact hits take priority over the picking radius.
    public DrawingNet? NetAt(PcbPoint point, bool back, HashSet<int>? layers, double tolerance)
    {
        int side = back ? 32 : 1;
        (bool Approximate, bool Opposite, double Distance) best = (true, true, double.PositiveInfinity);
        ushort hit = ushort.MaxValue;
        using var path = new SKPath();
        void Consider(ushort index, double distance, bool exact, bool opposite)
        {
            var rank = (!exact, opposite, distance);
            if (rank.CompareTo(best) >= 0) return;
            best = rank;
            hit = index;
        }

        foreach (var pad in _pads)
        {
            bool multi = PcbLayerGroups.IsMultiLayer(pad.Layer);
            if (layers != null ? !layers.Contains(pad.Layer) : !multi && pad.Layer != side) continue;
            if (!pad.IsPlated && pad.HoleSize > Coord.Zero) continue;
            bool bottom = multi ? back : pad.Layer == 32;
            var delta = point - Mm(pad.Location);
            if (_shaped.TryGetValue(pad, out var shapes))
            {
                foreach (var region in shapes)
                {
                    if (region.Layer != (bottom ? 32 : 1)) continue;
                    path.Reset();
                    path.FillType = SKPathFillType.EvenOdd;
                    AddContour(region.Outline);
                    foreach (var hole in region.Holes) AddContour(hole);
                    if (path.Contains((float)point.X, (float)point.Y))
                        Consider(pad.NetIndex, delta.Length, true, bottom != back);
                }
                continue;
            }
            var size = bottom ? pad.SizeBottom : pad.SizeTop;
            double w = size.X.ToMm()/2, h = size.Y.ToMm()/2;
            var local = delta.Rotate(-pad.Rotation) - PadOffset(pad, bottom);
            if (w <= 0 || h <= 0 || Math.Abs(local.X) > w+tolerance || Math.Abs(local.Y) > h+tolerance) continue;
            bool Contains(double extra)
            {
                PadPath(path, pad, bottom, (float)(w+extra), (float)(h+extra));
                return path.Contains((float)local.X, (float)local.Y);
            }
            bool exact = Contains(0);
            if (exact || tolerance > 0 && Contains(tolerance))
                Consider(pad.NetIndex, local.Length, exact, bottom != back);
        }
        foreach (var via in _vias)
        {
            if (layers != null ? !layers.Contains(via.Layer) : via.StartLayer != side && via.EndLayer != side) continue;
            double d = (point - Mm(via.Location)).Length, radius = via.Diameter.ToMm()/2;
            if (d <= radius + tolerance) Consider(via.NetIndex, d, d <= radius, false);
        }
        return _nets.GetValueOrDefault(hit);

        void AddContour(IReadOnlyList<CoordPoint> vertices)
        {
            if (vertices.Count < 3) return;
            var p = Mm(vertices[0]);
            path.MoveTo((float)p.X, (float)p.Y);
            for (int i = 1; i < vertices.Count; i++)
            {
                p = Mm(vertices[i]);
                path.LineTo((float)p.X, (float)p.Y);
            }
            path.Close();
        }
    }

    public void Highlight(DrawingNet net, SKCanvas canvas, DrawingContext context, CoordTransform transform,
        SKPath outline, bool back, CancellationToken token)
    {
        int side = back ? 32 : 1;
        const uint near = 0xffffe650, far = 0xff53dcff;
        var renderer = new PcbComponentRenderer(transform) { ViewSide = PcbViewSide.Both };
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0x9f071321) };
        if (!outline.IsEmpty) canvas.DrawPath(outline, paint);
        else canvas.DrawColor(paint.Color);
        using var path = new SKPath();
        float Scale(Coord value) => (float)transform.ScaleValue(value);
        // A low-opacity pour leaves the routed paths and terminals legible on GND.
        foreach (bool current in new[] { false, true })
        {
            token.ThrowIfCancellationRequested();
            renderer.LayerFilter = id => (id == side) == current;
            context.Ink = current ? 0x5cffe650u : 0x3953dcffu;
            renderer.Render(net.Areas, context);
        }
        void Terminal(SKPath shape, uint color)
        {
            paint.Style = SKPaintStyle.StrokeAndFill;
            paint.StrokeWidth = 3.4f;
            paint.Color = new SKColor(0xff102537);
            canvas.DrawPath(shape, paint);
            paint.StrokeWidth = 1.3f;
            paint.Color = new SKColor(color);
            canvas.DrawPath(shape, paint);
        }
        void DrillInk()
        {
            paint.Style = SKPaintStyle.Fill;
            paint.Color = new SKColor(0xff102537);
        }
        foreach (bool current in new[] { false, true })
        {
            token.ThrowIfCancellationRequested();
            uint color = current ? near : far;
            renderer.LayerFilter = id => (id == side) == current;
            context.Ink = color;
            renderer.Render(net.Routes, context);
            foreach (var pad in net.Pads)
            {
                bool multi = PcbLayerGroups.IsMultiLayer(pad.Layer);
                if ((multi || pad.Layer == side) != current) continue;
                bool bottom = multi ? back : pad.Layer == 32;
                var size = bottom ? pad.SizeBottom : pad.SizeTop;
                var (x, y) = transform.WorldToScreen(pad.Location);
                canvas.Save();
                canvas.Translate((float)x, (float)y);
                canvas.RotateDegrees((float)-pad.Rotation);
                if (!_shaped.ContainsKey(pad))
                {
                    PadPath(path, pad, bottom, Scale(size.X)/2, Scale(size.Y)/2);
                    var offset = PadOffset(pad, bottom) * (transform.Scale * Coord.UnitsPerMm);
                    path.Offset((float)offset.X, (float)-offset.Y);
                    Terminal(path, color);
                }
                DrillInk();
                PadDrill(canvas, pad, transform, paint);
                canvas.Restore();
            }
        }
        foreach (var via in net.Vias)
        {
            var (x,y) = transform.WorldToScreen(via.Location);
            canvas.Save();
            canvas.Translate((float)x, (float)y);
            path.Reset();
            path.AddCircle(0, 0, Scale(via.Diameter)/2);
            Terminal(path, via.StartLayer == side || via.EndLayer == side ? near : far);
            DrillInk();
            if (via.HoleSize > Coord.Zero) canvas.DrawCircle(0, 0, Scale(via.HoleSize)/2, paint);
            canvas.Restore();
        }
        context.Ink = null;
    }
}
