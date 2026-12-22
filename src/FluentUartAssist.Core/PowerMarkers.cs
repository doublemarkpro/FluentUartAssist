namespace FluentUartAssist.Core;

public readonly record struct PowerMarkers(int? M1, int? M2)
{
    // Keep marker identities stable even when they cross or one is removed.
    public PowerMarkers Place(int index)
    {
        if (M1 == index || M2 == index) return this;
        if (M1 == null) return new(index, M2);
        if (M2 == null) return new(M1, index);
        return Math.Abs(index - M1.Value) < Math.Abs(index - M2.Value) ? new(index, M2) : new(M1, index);
    }

    public PowerMarkers Remove(int marker) => marker switch
    {
        1 => new(null, M2),
        2 => new(M1, null),
        _ => this
    };

    public const double LabelWidth = 28;
    public static double LabelLeft(double x, double? other, bool first, double left, double right)
    {
        const double step = LabelWidth + 2;
        double single = Math.Clamp(x - LabelWidth / 2, left, Math.Max(left, right - LabelWidth));
        if (other is not double y || right - left < LabelWidth + step) return single;
        double second = Math.Clamp(y - LabelWidth / 2, left, right - LabelWidth);
        if (Math.Abs(single - second) >= step) return single;
        double start = Math.Clamp((x + y - LabelWidth - step) / 2, left, right - LabelWidth - step);
        return x < y || x == y && first ? start : start + step;
    }
}
