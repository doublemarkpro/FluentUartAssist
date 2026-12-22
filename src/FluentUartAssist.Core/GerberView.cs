namespace FluentUartAssist.Core;

public enum BoardSide { Front, Back, Stack }

public sealed record GerberStyle(GerberLayer Layer, bool Visible, double Opacity = 1, int Shade = 0)
{
    public static PcbBounds VisibleBounds(GerberBoard board, IEnumerable<GerberStyle> layers)
    {
        PcbBounds? bounds = null;
        foreach (var style in layers.Where(l => l.Visible && l.Opacity > 0))
            bounds = bounds?.Union(style.Layer.Bounds) ?? style.Layer.Bounds;
        return bounds ?? board.Bounds;
    }

    public static GerberStyle[] Preset(GerberBoard board, BoardSide side)
    {
        bool Show(GerberKind kind) => kind switch
        {
            GerberKind.TopMask or GerberKind.TopSilk => side == BoardSide.Front,
            GerberKind.BottomMask or GerberKind.BottomSilk => side == BoardSide.Back,
            GerberKind.TopCopper => side != BoardSide.Back,
            GerberKind.BottomCopper => side != BoardSide.Front,
            GerberKind.Inner => side == BoardSide.Stack,
            GerberKind.Outline or GerberKind.Drill => true,
            _ => false
        };
        bool known = board.Layers.Any(l => Show(l.Kind));
        int inner = 0, other = 0;
        return board.Layers.Select((layer, index) =>
        {
            // Isolate the first unclassified plot instead of obscuring it with every other file.
            bool visible = known ? Show(layer.Kind) : index == 0;
            double opacity = side != BoardSide.Stack ? 1 : layer.Kind switch
            {
                GerberKind.Inner => .42, GerberKind.TopCopper => .62, GerberKind.BottomCopper => .85, _ => 1
            };
            int shade = layer.Kind switch { GerberKind.Inner => inner++, GerberKind.Other => other++, _ => 0 };
            return new GerberStyle(layer, visible, opacity, shade);
        }).ToArray();
    }
}

public readonly record struct GerberView(PcbPoint Center, PcbPoint Origin, double Scale, int Turns, bool Back)
{
    // Back selects the physical side before rotation. Mirror reflects the current
    // screen horizontally after rotation, without changing layers or board coordinates.
    public bool Mirror { get; init; }
    private PcbPoint Reflect(PcbPoint point) => Mirror ? new(-point.X, point.Y) : point;
    public GerberView ToggleMirror(PcbPoint pivot) =>
        this with { Origin = pivot, Center = Board(pivot), Mirror = !Mirror };

    public static GerberView Fit(PcbBounds bounds, double width, double height, int turns, bool back)
    {
        double w = Math.Max(.1, bounds.Width), h = Math.Max(.1, bounds.Height);
        if ((turns & 1) != 0) (w,h) = (h,w);
        double scale = .87 * Math.Min(Math.Max(1,width-32)/w, Math.Max(1,height-28)/h);
        return new(bounds.Center, new(width/2+16, height/2+14), scale, turns, back);
    }

    public PcbPoint Screen(PcbPoint p)
    {
        var q = p-Center;
        return Origin + Reflect(new PcbPoint(Back ? -q.X : q.X, -q.Y).Rotate(Turns*90))*Scale;
    }

    public PcbPoint Board(PcbPoint p)
    {
        var q = Reflect(p-Origin).Rotate(-Turns*90)*(1/Scale);
        return Center + new PcbPoint(Back ? -q.X : q.X, -q.Y);
    }

    public GerberView Zoom(PcbPoint cursor, double factor) =>
        this with { Scale = Scale*factor, Origin = cursor + (Origin-cursor)*factor };

    public PcbPoint Snap(PcbPoint cursor, IEnumerable<GerberStyle> layers, double radius)
    {
        var raw = Board(cursor);
        PcbPoint closest = raw;
        double min = radius/Scale;
        foreach (var style in layers)
        {
            if (!style.Visible || style.Opacity <= 0) continue;
            foreach (var p in style.Layer.Anchors)
            {
                if (Math.Abs(raw.X-p.X) > min) continue;
                double d = (raw-p).Length;
                if (d < min) (closest,min) = (p,d);
            }
        }
        return closest;
    }
}
