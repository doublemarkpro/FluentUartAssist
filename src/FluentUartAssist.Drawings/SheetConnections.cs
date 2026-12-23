using FluentUartAssist.Core;
using OriginalCircuit.Altium.Connectivity;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using SkiaSharp;

namespace FluentUartAssist.Drawings;

internal static class DrawingGeometry
{
    public static double SegmentDistance(PcbPoint p, PcbPoint a, PcbPoint b)
    {
        var v = b-a;
        var d = p-a;
        double lengthSquared = v.X*v.X + v.Y*v.Y;
        if (lengthSquared == 0) return d.Length;
        double t = Math.Clamp((v.X*d.X + v.Y*d.Y)/lengthSquared, 0, 1);
        return (d-v*t).Length;
    }
}

// Connectivity comes from the single-sheet solver, never from visual proximity.
// A click radius only chooses an existing net, it cannot merge nearby wires.
internal sealed class SheetConnections
{
    private readonly List<DrawingNet> _nets = [];

    public SheetConnections(SchDocument sheet, DrawingNetMap map, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var netlist = SchematicNetlistBuilder.Build(sheet, new NetlistOptions { ExtractIntents = false });
        // Measure annotation bounds once at a fixed resolution in board coordinates.
        // The context reports text placement even though the scratch canvas clips it.
        const double scale = 32;
        var renderer = new SchComponentRenderer(new CoordTransform { Scale = scale / Coord.UnitsPerMm });
        renderer.SetFonts(sheet.Fonts);
        using var scratch = new SKBitmap(1,1);
        using var canvas = new SKCanvas(scratch);
        foreach (var net in netlist.Nets)
        {
            token.ThrowIfCancellationRequested();
            var circuit = new SheetCircuit(net, renderer, canvas, scale);
            var drawingNet = new DrawingNet(net.Name) { Circuit = circuit };
            _nets.Add(drawingNet);
            map.Add(drawingNet);
            foreach (var pin in net.Pins)
                map.AddPin(drawingNet, pin.ComponentDesignator, pin.PinDesignator);
        }
    }

    public DrawingNet? NetAt(PcbPoint point, double tolerance)
    {
        DrawingNet? best = null;
        double distance = double.PositiveInfinity;
        foreach (var net in _nets)
        {
            double d = net.Circuit!.Distance(point);
            if (d <= tolerance + 1e-6 && d < distance)
            {
                best = net;
                distance = d;
                if (d == 0) break;
            }
        }
        return best;
    }
}

internal sealed class SheetCircuit
{
    private readonly List<(PcbPoint A, PcbPoint B)> _lines = [];
    private readonly List<PcbPoint> _contacts = [];
    private readonly List<PcbBounds> _labels = [];
    private readonly List<object> _symbols = [];
    public int WireCount { get; }
    public int PinCount { get; }

    private static PcbPoint Mm(CoordPoint point) => new(point.X.ToMm(), point.Y.ToMm());

    public SheetCircuit(SchematicNet net, SchComponentRenderer renderer, SKCanvas canvas, double scale)
    {
        PinCount = net.Pins.Count;
        using var context = new DrawingContext(canvas)
        {
            TextBounds = r => _labels.Add(new(r.Left/scale, -r.Bottom/scale, r.Right/scale, -r.Top/scale))
        };
        foreach (var pin in net.Pins)
        {
            if (pin.IsHidden) continue;
            var tip = Mm(pin.Location);
            _lines.Add((Mm(pin.Pin.Location), tip));
            _contacts.Add(tip);
        }
        foreach (var source in net.SourcePrimitives)
        {
            switch (source)
            {
                case SchWire wire:
                    WireCount++;
                    for (int i = 1; i < wire.Vertices.Count; i++)
                        _lines.Add((Mm(wire.Vertices[i-1]), Mm(wire.Vertices[i])));
                    break;
                case SchNetLabel label:
                    _symbols.Add(label);
                    renderer.RenderNetLabel(context, label);
                    _contacts.Add(Mm(label.Location));
                    break;
                case SchPowerObject power:
                    _symbols.Add(power);
                    renderer.RenderPowerObject(context, power);
                    var p = Mm(power.Location);
                    _lines.Add((p, p + new PcbPoint(Coord.FromMils(60).ToMm(), 0).Rotate(power.Rotation)));
                    _contacts.Add(p);
                    break;
                case SchPort port:
                    _symbols.Add(port);
                    var start = Mm(port.Location);
                    var w = port.Width > Coord.Zero ? port.Width : Coord.FromMils(100);
                    var h = port.Height > Coord.Zero ? port.Height : Coord.FromMils(20);
                    _labels.Add(new(start.X, start.Y-h.ToMm()/2, start.X+w.ToMm(), start.Y+h.ToMm()/2));
                    _contacts.Add(start);
                    break;
            }
        }
    }

    public double Distance(PcbPoint point)
    {
        double min = double.PositiveInfinity;
        foreach (var (a,b) in _lines)
            min = Math.Min(min, DrawingGeometry.SegmentDistance(point, a, b));
        foreach (var p in _contacts) min = Math.Min(min, (p-point).Length);
        foreach (var box in _labels)
            if (point.X >= box.Left && point.X <= box.Right && point.Y >= box.Bottom && point.Y <= box.Top)
                return Math.Min(min, 1e-7);
        return min;
    }

    public void Highlight(SKCanvas canvas, DrawingContext context, SchDocument sheet, CoordTransform transform)
    {
        var renderer = new SchComponentRenderer(transform);
        renderer.SetFonts(sheet.Fonts);
        var (ox, oy) = transform.WorldToScreen(default(CoordPoint));
        double scale = transform.Scale * Coord.UnitsPerMm;
        SKPoint Screen(PcbPoint p) => new((float)(ox + p.X*scale), (float)(oy - p.Y*scale));
        const uint ink = 0xffba3108;
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0xffffe687), StrokeCap = SKStrokeCap.Round };
        foreach (var box in _labels)
        {
            var a = Screen(new(box.Left, box.Top));
            var b = Screen(new(box.Right, box.Bottom));
            canvas.DrawRoundRect(new SKRect(a.X-2,a.Y-1,b.X+2,b.Y+1), 2, 2, paint);
        }
        float width = Math.Max(1.8f, (float)transform.ScaleValue(Coord.FromMils(12)));
        foreach (bool halo in new[] { true, false })
        {
            paint.Color = new SKColor(halo ? 0xffffd85c : ink);
            paint.StrokeWidth = halo ? width+3 : width;
            foreach (var (a,b) in _lines) canvas.DrawLine(Screen(a), Screen(b), paint);
            foreach (var point in _contacts) canvas.DrawCircle(Screen(point), paint.StrokeWidth/2+1, paint);
        }
        context.Ink = ink;
        foreach (var symbol in _symbols)
        {
            switch (symbol)
            {
                case SchNetLabel label: renderer.RenderNetLabel(context, label); break;
                case SchPowerObject power: renderer.RenderPowerObject(context, power); break;
                case SchPort port:
                    context.Ink = null;
                    renderer.RenderPort(context, port);
                    context.Ink = ink;
                    break;
            }
        }
        context.Ink = null;
    }
}
