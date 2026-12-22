using FluentUartAssist.Core;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;

namespace FluentUartAssist.Drawings;

public enum OutlineSource { Auto, BoardShape, Mechanical1, KeepOut }

public sealed record BoardOutline(OutlineSource Source, PcbBounds Bounds, PcbPoint[] Points)
{
    public bool Closed => Points.Length >= 3;
    public int Layer => Source switch { OutlineSource.Mechanical1 => 57, OutlineSource.KeepOut => 56, _ => 0 };
    public string Title => Source switch
    {
        OutlineSource.Mechanical1 => "机械层 1",
        OutlineSource.KeepOut => "禁止布线",
        _ => "内置板形"
    };

    private static PcbPoint Mm(CoordPoint p) => new(p.X.ToMm(), p.Y.ToMm());

    private static IEnumerable<(PcbPoint[] Points, double Width)> Strokes(PcbDocument board, int layer)
    {
        // Footprint courtyards and component keepouts are never board outlines.
        foreach (var t in board.Tracks.OfType<PcbTrack>())
            if (t.Layer == layer && t.IsFreePrimitive)
                yield return ([Mm(t.Start), Mm(t.End)], Math.Max(.001, t.Width.ToMm()));

        foreach (var a in board.Arcs.OfType<PcbArc>())
        {
            if (a.Layer != layer || !a.IsFreePrimitive || a.Radius.ToRaw() <= 0 ||
                !double.IsFinite(a.StartAngle) || !double.IsFinite(a.EndAngle)) continue;
            double sweep = (a.EndAngle % 360 - a.StartAngle % 360) % 360;
            if (sweep <= 0) sweep += 360;
            int steps = (int)Math.Ceiling(sweep / 2);
            var radius = new PcbPoint(a.Radius.ToMm(), 0);
            var points = new PcbPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
                points[i] = Mm(a.Center) + radius.Rotate(a.StartAngle % 360 + sweep*i/steps);
            yield return (points, Math.Max(.001, a.Width.ToMm()));
        }

        foreach (var r in board.Regions.OfType<PcbRegion>())
            if (r.Layer == layer && r.IsFreePrimitive && r.Kind == 0 && r.IsBoardCutout != true)
                yield return (r.Outline.Select(Mm).ToArray(), 0);
    }

    private static PcbBounds Extend(PcbBounds? box, PcbPoint p) =>
        box?.Extend(p) ?? new PcbBounds(p.X, p.Y, p.X, p.Y);

    private static double Area(PcbPoint[] points)
    {
        double area = 0;
        var prev = points[^1];
        foreach (var p in points)
        {
            area += prev.X * p.Y - prev.Y * p.X;
            prev = p;
        }
        return Math.Abs(area) / 2;
    }

    private static BoardOutline? FromLayer(PcbDocument board, OutlineSource source, CancellationToken token)
    {
        int layer = source == OutlineSource.Mechanical1 ? 57 : 56;
        PcbBounds? raw = null;
        IEnumerable<(PcbPoint[],double)> Collect()
        {
            foreach (var stroke in Strokes(board, layer))
            {
                foreach (var p in stroke.Points) raw = Extend(raw, p);
                yield return stroke;
            }
        }

        var loops = PcbContours.Trace(Collect(), token);
        if (raw == null || loops == null) return null;
        var outer = loops.Where(c => c.Length >= 3).MaxBy(Area);
        if (outer != null && Area(outer) > .0001)
            return new(source, Box(outer), outer);
        // Unclosed drafting lines are available manually, never filled or silently bridged.
        return new(source, raw.Value.Extend(raw.Value.Center, .1), []);
    }

    private static PcbBounds Box(PcbPoint[] path) =>
        path.Aggregate(Extend(null, path[0]), (bounds, point) => bounds.Extend(point));

    internal static BoardOutline[] Read(PcbDocument board, CancellationToken token)
    {
        List<BoardOutline> choices = [];
        var native = board.GetBoardOutline().Select(Mm).ToArray();
        if (native.Length >= 3 && Area(native) > .0001)
            choices.Add(new(OutlineSource.BoardShape, Box(native), native));
        foreach (var source in new[] { OutlineSource.Mechanical1, OutlineSource.KeepOut })
            if (FromLayer(board, source, token) is { } outline) choices.Add(outline);
        return choices.ToArray();
    }

    internal static BoardOutline? Choose(PcbDocument board, BoardOutline[] choices)
    {
        var native = choices.FirstOrDefault(c => c.Source == OutlineSource.BoardShape);
        if (board.EmbeddedBoards.Count > 0 && native != null) return native;
        PcbBounds? circuit = null;
        foreach (var pad in board.Pads.OfType<PcbPad>()) circuit = Extend(circuit, Mm(pad.Location));
        foreach (var via in board.Vias.OfType<PcbVia>()) circuit = Extend(circuit, Mm(via.Location));
        foreach (var t in board.Tracks.OfType<PcbTrack>())
        {
            if (!PcbLayerGroups.IsCopper(t.Layer)) continue;
            circuit = Extend(Extend(circuit, Mm(t.Start)), Mm(t.End));
        }
        // Discard internal keepouts. Allow a small overhang for edge pads and connectors.
        bool Covers(BoardOutline c) => circuit is not { } b ||
            c.Bounds.Left <= b.Left + 1 && c.Bounds.Right >= b.Right - 1 &&
            c.Bounds.Bottom <= b.Bottom + 1 && c.Bounds.Top >= b.Top - 1;
        var alternate = choices.Where(c => c.Closed && c != native && Covers(c))
            .MaxBy(c => Area(c.Points));
        if (alternate == null) return native;
        if (native == null || !Covers(native)) return alternate;
        // Some legacy projects retain a rectangular page around a routed perimeter.
        // Require independent, matching artwork on both layers before preferring the
        // tighter shape over a reasonably sized Board6. Ignore winding and start point.
        if (circuit is { } content && content.Width >= .8 * alternate.Bounds.Width &&
            content.Height >= .8 * alternate.Bounds.Height && native.Points.Length <= 5 &&
            Math.Abs(Area(native.Points) - native.Bounds.Width * native.Bounds.Height) < .001 &&
            native.Bounds.Left < alternate.Bounds.Left && native.Bounds.Right > alternate.Bounds.Right &&
            native.Bounds.Bottom < alternate.Bounds.Bottom && native.Bounds.Top > alternate.Bounds.Top &&
            alternate.Bounds.Width * alternate.Bounds.Height - Area(alternate.Points) > .01 &&
            choices.FirstOrDefault(c => c.Closed && c != native && c != alternate) is { } other &&
            SamePerimeter(alternate.Points, other.Points))
            return alternate;
        // Prefer the authored board shape, except for an oversized template around a
        // much tighter drawn perimeter that is well supported by the circuitry.
        if (circuit is { } occupied && occupied.Width >= alternate.Bounds.Width * .6 &&
            occupied.Height >= alternate.Bounds.Height * .6 && Area(native.Points) > 2 * Area(alternate.Points))
            return alternate;
        return native;
    }

    private static bool SamePerimeter(PcbPoint[] a, PcbPoint[] b)
    {
        if (a.Length != b.Length) return false;
        static PcbPoint Rounded(PcbPoint p) => new(Math.Round(p.X, 3), Math.Round(p.Y, 3));
        int start = Array.FindIndex(b, p => Rounded(p) == Rounded(a[0]));
        if (start < 0) return false;
        bool forward = true, reverse = true;
        for (int i = 1; i < a.Length && (forward || reverse); i++)
        {
            forward &= Rounded(a[i]) == Rounded(b[(start + i) % b.Length]);
            reverse &= Rounded(a[i]) == Rounded(b[(start - i + b.Length) % b.Length]);
        }
        return forward || reverse;
    }
}
