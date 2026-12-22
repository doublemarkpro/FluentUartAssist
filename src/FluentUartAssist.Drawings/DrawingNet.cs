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
    internal SheetCircuit? Circuit { get; init; }
    public int WireCount => Circuit?.WireCount ?? 0;
    public int PinCount => Circuit?.PinCount ?? 0;
    internal List<PcbPad> Pads { get; } = [];
    internal List<PcbVia> Vias { get; } = [];
    private PcbComponent? _routes, _areas;
    internal PcbComponent Routes => _routes ??= new();
    internal PcbComponent Areas => _areas ??= new();
}

internal sealed partial class PcbSurface
{
    private readonly Dictionary<ushort, DrawingNet> _nets = [];

    // Capture layer IDs once: the raw renderer temporarily masks some poured
    // regions during its second pass, while a click can arrive on the UI thread.
    private readonly List<(int Layer, ushort Net, object Shape)> _traces = [], _areas = [];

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

    private static double ArcDistance(PcbPoint point, PcbArc arc)
    {
        var v = point - Mm(arc.Center);
        double radius = arc.Radius.ToMm();
        double sweep = arc.EndAngle - arc.StartAngle;
        if (sweep <= 0) sweep += 360;
        double angle = Math.Atan2(v.Y, v.X) * 180 / Math.PI - arc.StartAngle;
        if ((angle % 360 + 360) % 360 <= sweep) return Math.Abs(v.Length - radius);
        var r = new PcbPoint(radius, 0);
        return Math.Min((v-r.Rotate(arc.StartAngle)).Length, (v-r.Rotate(arc.EndAngle)).Length);
    }

    private static bool InsideFill(PcbPoint point, PcbFill fill)
    {
        var a = Mm(fill.Corner1);
        var b = Mm(fill.Corner2);
        var local = (point - (a+b)*.5).Rotate(-fill.Rotation);
        return Math.Abs(local.X)*2 <= Math.Abs(a.X-b.X) && Math.Abs(local.Y)*2 <= Math.Abs(a.Y-b.Y);
    }

    public DrawingNet? NetAt(PcbPoint point, bool back, HashSet<int>? layers, double tolerance,
        SurfaceLayers surface, PourMode pour, BoardOutline? outline)
    {
        int side = back ? 32 : 1;
        bool Visible(int layer, SurfaceLayers part) => layers?.Contains(layer) ??
            (layer == side && (surface & part) != 0);
        // Prefer real terminals over tracks and underlying pours. Keep a hit
        // even on unassigned copper so it can't select a net behind it.
        (bool Opposite, int Priority, double Distance) best = (true, int.MaxValue, double.PositiveInfinity);
        ushort hit = ushort.MaxValue;
        using var path = new SKPath();
        void Consider(ushort index, double distance, int priority, bool opposite)
        {
            var rank = (opposite, priority, distance);
            if (rank.CompareTo(best) >= 0) return;
            best = rank;
            hit = index;
        }

        if (layers == null && outline is { Closed: true })
        {
            foreach (var p in outline.Points)
            {
                if (path.IsEmpty) path.MoveTo((float)p.X, (float)p.Y);
                else path.LineTo((float)p.X, (float)p.Y);
            }
            path.Close();
            if (!path.Contains((float)point.X, (float)point.Y) || _cutouts.Any(InsideRegion)) return null;
        }
        if (layers != null || (surface & SurfaceLayers.Pads) != 0) PickTerminals();
        foreach (var (layer, net, shape) in _traces)
        {
            if (!Visible(layer, SurfaceLayers.Copper)) continue;
            var (distance, radius) = shape switch
            {
                PcbTrack t => (DrawingGeometry.SegmentDistance(point, Mm(t.Start), Mm(t.End)), t.Width.ToMm()/2),
                PcbArc a => (ArcDistance(point, a), a.Width.ToMm()/2),
                _ => (double.PositiveInfinity, 0d)
            };
            if (distance <= radius+tolerance) Consider(net, distance, distance <= radius ? 1 : 3, layer != side);
        }
        if (!best.Opposite && best.Priority <= 1) return _nets.GetValueOrDefault(hit);
        foreach (var (layer, net, shape) in _areas)
        {
            bool poured = shape is PcbRegion r && r.PolygonIndex != ushort.MaxValue;
            if (poured && layers != null && pour == PourMode.Hidden) continue;
            if (!Visible(layer, poured ? SurfaceLayers.Pours : SurfaceLayers.Copper)) continue;
            if (shape is PcbRegion region ? InsideRegion(region) : InsideFill(point, (PcbFill)shape))
                Consider(net, 0, poured ? 5 : 4, layer != side);
        }
        return _nets.GetValueOrDefault(hit);

        bool InsideRegion(PcbRegion region)
        {
            path.Reset();
            path.FillType = SKPathFillType.EvenOdd;
            AddContour(region.Outline);
            foreach (var hole in region.Holes) AddContour(hole);
            return path.Contains((float)point.X, (float)point.Y);
        }

        void PickTerminals()
        {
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
                        if (InsideRegion(region)) Consider(pad.NetIndex, delta.Length, 0, bottom != back);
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
                    Consider(pad.NetIndex, local.Length, exact ? 0 : 2, bottom != back);
            }
            foreach (var via in _vias)
            {
                if (layers != null ? !layers.Contains(via.Layer) : via.StartLayer != side && via.EndLayer != side) continue;
                double d = (point - Mm(via.Location)).Length, radius = via.Diameter.ToMm()/2;
                if (d <= radius + tolerance) Consider(via.NetIndex, d, d <= radius ? 0 : 2, false);
            }
        }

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
