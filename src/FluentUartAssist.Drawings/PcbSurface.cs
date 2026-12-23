using FluentUartAssist.Core;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using SkiaSharp;

namespace FluentUartAssist.Drawings;

[Flags]
public enum SurfaceLayers { None = 0, Silk = 1, Mask = 2, Copper = 4, Pads = 8, Pours = 16, All = 31 }

// Keep the original board intact. The lightweight components index the actual artwork
// by manufacturing pass, while pad stacks and drill hits are specific to each side.
internal sealed partial class PcbSurface
{
    private readonly PcbDocument _board;
    private readonly PcbComponent _copper = new(), _pours = new(), _windows = new(), _custom = new();
    private readonly Dictionary<PcbPad, List<PcbRegion>> _shaped = [];
    private readonly List<PcbRegion> _cutouts = [];
    private readonly PcbPad[] _pads;
    private readonly PcbVia[] _vias;

    public PcbSurface(PcbDocument board, DrawingNetMap map)
    {
        _board = board;
        var parts = board.Components.Cast<PcbComponent>().ToArray();
        _pads = board.Pads.Concat(parts.SelectMany(p => p.Pads)).OfType<PcbPad>().Distinct().ToArray();
        _vias = board.Vias.Concat(parts.SelectMany(p => p.Vias)).OfType<PcbVia>().Distinct().ToArray();
        foreach (var p in _pads) Network(p.NetIndex)?.Pads.Add(p);
        foreach (var v in _vias) Network(v.NetIndex)?.Vias.Add(v);
        // Altium commonly stores the net on the polygon, leaving every cached
        // region at 0xffff. Resolve by the reader's exact net name, never proximity.
        var names = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (int i = 0; i < Math.Min(board.Nets.Count, ushort.MaxValue); i++)
            if (board.GetNetName(i) is { Length: > 0 } name) names.TryAdd(name, (ushort)i);
        ushort RegionNet(PcbRegion region)
        {
            if (region.PolygonIndex != ushort.MaxValue && region.PolygonIndex < board.Polygons.Count &&
                board.Polygons[region.PolygonIndex].Net is { } name && names.TryGetValue(name, out var net))
                return net;
            return region.NetIndex;
        }
        PcbComponent? Art(int layer) => layer switch { 1 or 32 => _copper, 37 or 38 => _windows, _ => null };
        foreach (var t in board.Tracks.Concat(parts.SelectMany(p => p.Tracks)).OfType<PcbTrack>().Distinct())
        {
            Art(t.Layer)?.AddTrack(t);
            if (PcbLayerGroups.IsCopper(t.Layer))
            {
                _traces.Add((t.Layer, t.NetIndex, t));
                Network(t.NetIndex)?.Routes.AddTrack(t);
            }
        }
        foreach (var a in board.Arcs.Concat(parts.SelectMany(p => p.Arcs)).OfType<PcbArc>().Distinct())
        {
            Art(a.Layer)?.AddArc(a);
            if (PcbLayerGroups.IsCopper(a.Layer))
            {
                _traces.Add((a.Layer, a.NetIndex, a));
                Network(a.NetIndex)?.Routes.AddArc(a);
            }
        }
        foreach (var f in board.Fills.Concat(parts.SelectMany(p => p.Fills)).OfType<PcbFill>().Distinct())
        {
            Art(f.Layer)?.AddFill(f);
            if (PcbLayerGroups.IsCopper(f.Layer))
            {
                _areas.Add((f.Layer, f.NetIndex, f));
                Network(f.NetIndex)?.Areas.AddFill(f);
            }
        }
        foreach (var t in board.Texts.Concat(parts.SelectMany(p => p.Texts)).OfType<PcbText>().Distinct())
            Art(t.Layer)?.AddText(t);
        foreach (var r in board.Regions.Concat(parts.SelectMany(p => p.Regions)).OfType<PcbRegion>().Distinct())
        {
            if (r.IsBoardCutout == true) { _cutouts.Add(r); continue; }
            if (r.Kind != 0) continue;
            if (PcbLayerGroups.IsCopper(r.Layer))
            {
                if (r.CustomShapeOf is { } owner) Network(owner.NetIndex)?.Routes.AddRegion(r);
                else
                {
                    var index = RegionNet(r);
                    _areas.Add((r.Layer, index, r));
                    Network(index)?.Areas.AddRegion(r);
                }
            }
            if (Art(r.Layer) is not { } art) continue;
            if (r.CustomShapeOf is { } pad && art == _copper)
            {
                if (!_shaped.TryGetValue(pad, out var shapes)) _shaped[pad] = shapes = [];
                shapes.Add(r);
                _custom.AddRegion(r);
            }
            else if (r.PolygonIndex != ushort.MaxValue && art == _copper) _pours.AddRegion(r);
            else art.AddRegion(r);
        }
        foreach (var net in _nets.Values) map.Add(net);
        foreach (var pad in _pads)
        {
            if ((uint)pad.ComponentIndex >= parts.Length || !_nets.TryGetValue(pad.NetIndex, out var net)) continue;
            map.AddPin(net, parts[pad.ComponentIndex].Designator, pad.Designator);
        }
        // Footprint-owned pads may have no flat-list component index.
        foreach (var part in parts)
            foreach (var pad in part.Pads.OfType<PcbPad>())
                if (pad.ComponentIndex < 0 && _nets.TryGetValue(pad.NetIndex, out var net))
                    map.AddPin(net, part.Designator, pad.Designator);
    }

    private static float PadRadius(PcbPad pad, bool back, float w, float h) =>
        Math.Min(w, h) * ((back ? pad.ShapeBottom : pad.ShapeTop) switch
        {
            PadShape.Rectangular => 0,
            PadShape.RoundedRectangle => pad.CornerRadiusPercentage / 100f,
            _ => 1
        });

    private static void PadPath(SKPath path, PcbPad pad, bool back, float w, float h)
    {
        path.Reset();
        var shape = back ? pad.ShapeBottom : pad.ShapeTop;
        if (shape == PadShape.Octagonal)
        {
            float d = Math.Min(w, h) * .58578644f;
            path.MoveTo(-w+d, -h); path.LineTo(w-d, -h); path.LineTo(w, -h+d); path.LineTo(w, h-d);
            path.LineTo(w-d, h); path.LineTo(-w+d, h); path.LineTo(-w, h-d); path.LineTo(-w, -h+d);
            path.Close();
        }
        else
        {
            float radius = PadRadius(pad, back, w, h);
            path.AddRoundRect(new SKRect(-w, -h, w, h), radius, radius);
        }
    }

    // Both the artwork and the net overlay draw in the pad's rotated local frame.
    private static void PadDrill(SKCanvas canvas, PcbPad pad, CoordTransform transform, SKPaint paint)
    {
        float r = (float)transform.ScaleValue(pad.HoleSize) / 2;
        if (r <= 0) return;
        canvas.RotateDegrees((float)-pad.HoleRotation);
        float a = pad.HoleType == PadHoleType.Slot
            ? Math.Max(r, (float)transform.ScaleValue(Coord.FromRaw(pad.HoleSlotLength)) / 2) : r;
        float radius = pad.HoleType == PadHoleType.Square ? 0 : r;
        canvas.DrawRoundRect(-a, -r, a * 2, r * 2, radius, radius, paint);
    }

    public void Paint(SKCanvas canvas, DrawingContext context, CoordTransform transform, SKPath outline,
        bool back, SurfaceLayers layers, PcbColors colors, CancellationToken token)
    {
        int side = back ? 32 : 1;
        bool Has(SurfaceLayers layer) => (layers & layer) != 0;
        var renderer = new PcbComponentRenderer(transform) { ViewSide = PcbViewSide.Both };
        void Art(PcbComponent art, int layer, uint ink)
        {
            token.ThrowIfCancellationRequested();
            renderer.LayerFilter = id => id == layer;
            context.Ink = ink;
            renderer.Render(art, context);
        }

        canvas.Save();
        canvas.ClipPath(outline, antialias: true);
        using var paint = new SKPaint { IsAntialias = true };
        using var path = new SKPath();
        foreach (var r in _cutouts)
        {
            if (r.Outline.Count < 3) continue;
            path.Reset();
            foreach (var p in r.Outline)
            {
                var (x, y) = transform.WorldToScreen(p);
                if (path.IsEmpty) path.MoveTo((float)x, (float)y);
                else path.LineTo((float)x, (float)y);
            }
            path.Close();
            canvas.ClipPath(path, SKClipOperation.Difference, true);
        }
        // Use the same substrate, copper and translucent solder resist as Gerber.
        canvas.DrawColor(new SKColor(0xff000000 | colors.Base));
        uint copper = 0xff000000 | colors.Copper(back);
        if (Has(SurfaceLayers.Pours)) Art(_pours, side, copper);
        if (Has(SurfaceLayers.Copper)) Art(_copper, side, copper);

        float Scale(Coord length) => (float)transform.ScaleValue(length);
        void Pads(bool openings, bool drill)
        {
            token.ThrowIfCancellationRequested();
            paint.Color = new SKColor(0xff000000 | (drill ? colors.Holes : colors.Pads));
            foreach (var pad in _pads)
            {
                if (pad.Layer != side && !PcbLayerGroups.IsMultiLayer(pad.Layer)) continue;
                if (openings && (pad.IsTenting || (back ? pad.IsTentingBottom : pad.IsTentingTop))) continue;
                var (x, y) = transform.WorldToScreen(pad.Location);
                if (drill)
                {
                    if (pad.HoleSize <= Coord.Zero) continue;
                    canvas.Save();
                    canvas.Translate((float)x, (float)y);
                    canvas.RotateDegrees((float)-pad.Rotation);
                    PadDrill(canvas, pad, transform, paint);
                    canvas.Restore();
                    continue;
                }
                if (_shaped.ContainsKey(pad) || (!pad.IsPlated && pad.HoleSize > Coord.Zero)) continue;
                var size = back ? pad.SizeBottom : pad.SizeTop;
                float extra = openings ? Scale(pad.SolderMaskExpansion) : 0;
                float w = Scale(size.X) / 2 + extra, h = Scale(size.Y) / 2 + extra;
                if (w <= 0 || h <= 0) continue;
                canvas.Save();
                canvas.Translate((float)x, (float)y);
                canvas.RotateDegrees((float)-pad.Rotation);
                var offset = PadOffset(pad, back) * (transform.Scale * Coord.UnitsPerMm);
                canvas.Translate((float)offset.X, (float)-offset.Y);
                if ((back ? pad.ShapeBottom : pad.ShapeTop) == PadShape.Octagonal)
                {
                    PadPath(path, pad, back, w, h);
                    canvas.DrawPath(path, paint);
                }
                else
                {
                    float radius = PadRadius(pad, back, w, h);
                    canvas.DrawRoundRect(-w, -h, w * 2, h * 2, radius, radius, paint);
                }
                canvas.Restore();
            }
            foreach (var via in _vias)
            {
                if (via.StartLayer != side && via.EndLayer != side) continue;
                if (openings && (via.IsTented || (back ? via.IsTentingBottom : via.IsTentingTop))) continue;
                var (x, y) = transform.WorldToScreen(via.Location);
                float r = Scale(drill ? via.HoleSize : via.Diameter) / 2;
                if (openings) r += Scale(via.SolderMaskExpansion);
                if (r > 0) canvas.DrawCircle((float)x, (float)y, r, paint);
            }
            if (!drill) Art(_custom, side, 0xff000000 | colors.Pads);
        }

        if (Has(SurfaceLayers.Pads)) Pads(false, false);
        if (Has(SurfaceLayers.Mask) || Has(SurfaceLayers.Silk))
        {
            // Keep both the resist and the legend off exposed pads.
            canvas.SaveLayer();
            if (Has(SurfaceLayers.Mask)) canvas.DrawColor(new SKColor(0xa8000000 | colors.Mask(back)));
            if (Has(SurfaceLayers.Silk))
            {
                token.ThrowIfCancellationRequested();
                renderer.LayerFilter = id => id == (back ? 34 : 33);
                context.Ink = 0xff000000 | colors.Silk;
                context.Silk = true;
                canvas.SaveLayer();
                renderer.Render(_board, context);
                canvas.Restore();
                context.Silk = false;
            }
            using var erase = new SKPaint { BlendMode = SKBlendMode.DstOut };
            canvas.SaveLayer(erase);
            Art(_windows, back ? 38 : 37, 0xffffffff);
            if (Has(SurfaceLayers.Pads)) Pads(true, false);
            canvas.Restore();
            canvas.Restore();
        }
        if (Has(SurfaceLayers.Pads)) Pads(false, true);
        context.Ink = null;
        canvas.Restore();
    }
}
