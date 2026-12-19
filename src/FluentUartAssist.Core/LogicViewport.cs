namespace FluentUartAssist.Core;

public readonly record struct LogicViewport(long Left, long Right)
{
    public long Width => Right - Left;

    public static LogicViewport Fit(long count, double center, double width)
    {
        long span = Math.Clamp((long)Math.Round(width), Math.Min(16, count), count);
        long left = Math.Clamp((long)Math.Round(center - span / 2.0), 0, count - span);
        return new(left, left + span);
    }

    public LogicViewport Zoom(long count, double fraction, int delta)
    {
        double anchor = Math.Clamp(fraction, 0, 1);
        double width = Math.Clamp(Math.Round(Width * Math.Pow(1.5, -Math.Clamp(delta / 120d, -8, 8))),
            Math.Min(16, count), count);
        return Fit(count, Left + Width * anchor + width * (.5 - anchor), width);
    }

    public long Snap(long sample, double tolerance, IEnumerable<LogicChannel> channels)
    {
        long best = sample;
        foreach (var line in channels)
        {
            int pos = line.After(sample);
            for (int i = Math.Max(0, pos - 1); i <= pos && i < line.Edges.Length; i++)
            {
                long edge = line.Edges[i];
                long distance = Math.Abs(sample - edge);
                if (distance > tolerance || edge < Left || edge > Right) continue;
                tolerance = distance;
                best = edge;
            }
        }
        return best;
    }
}
