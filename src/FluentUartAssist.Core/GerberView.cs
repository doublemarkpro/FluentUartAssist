namespace FluentUartAssist.Core;

public enum BoardSide { Front, Back, Stack }

public sealed record GerberStyle(GerberLayer Layer, bool Visible, double Opacity = 1)
{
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
        return board.Layers.Select(l => new GerberStyle(l, !known || Show(l.Kind),
            side == BoardSide.Stack && l.Kind is GerberKind.Inner or GerberKind.TopCopper ? .65 : 1)).ToArray();
    }
}

public readonly record struct GerberView(PcbPoint Center, PcbPoint Origin, double Scale, int Turns, bool Back)
{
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
        return Origin + new PcbPoint(Back ? -q.X : q.X, -q.Y).Rotate(Turns*90)*Scale;
    }

    public PcbPoint Board(PcbPoint p)
    {
        var q = (p-Origin).Rotate(-Turns*90)*(1/Scale);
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
