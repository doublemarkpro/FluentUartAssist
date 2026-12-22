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

    private (int Column, int From, int To) EdgePixels(long sample, int columns, int stroke)
    {
        int x = (int)((sample - Left) * columns / Width);
        int from = Math.Max(0, x - stroke / 2);
        return (x, from, Math.Min(columns, from + stroke));
    }

    // A snapped marker belongs at the center of the transition, including a
    // partial stroke clipped at the edge of the bitmap.
    public double MarkerCenter(long sample, int columns, int stroke)
    {
        if (sample <= Left) return 0;
        if (sample >= Right) return columns;
        var (_, from, to) = EdgePixels(sample, columns, stroke);
        return (from + to) / 2d;
    }

    // The top and bottom rows are the only two signal levels. A transition
    // occupies the full height, including pulses shorter than one screen pixel.
    public void DrawSignal(LogicChannel channel, Span<uint> pixels, int columns, int stroke, uint color)
    {
        if (Width <= 0 || columns <= 0 || pixels.Length % columns != 0 || stroke <= 0 ||
            pixels.Length / columns < 2 * stroke) throw new ArgumentException("波形绘制区域无效。");
        pixels.Clear();
        int height = pixels.Length / columns;
        int index = channel.After(Left), stop = channel.After(Right - 1);
        int cursor = 0;
        while (index < stop)
        {
            var (x, from, to) = EdgePixels(channel.Edges[index], columns, stroke);
            bool high = channel.Initial ^ ((index & 1) != 0);
            Fill(pixels, columns, cursor, from, high ? 0 : height - stroke, stroke, color);
            Fill(pixels, columns, Math.Max(cursor, from), to, 0, height, color);
            cursor = to;

            // Exact inverse of floor((sample - Left) * columns / Width).
            // Skip a dense column in one search. The index parity determines the
            // outgoing level even when dozens of transitions share that column.
            long last = Left + ((x + 1L) * Width - 1) / columns;
            index++;
            if (index < stop && channel.Edges[index] <= last) index = channel.After(last);
        }
        bool finalHigh = channel.Initial ^ ((index & 1) != 0);
        Fill(pixels, columns, cursor, columns, finalHigh ? 0 : height - stroke, stroke, color);
    }

    // One full-height bar per active time bin, regardless of edge count or channel.
    public static void DrawOverview(IEnumerable<LogicChannel> channels, long count, Span<uint> pixels,
        int columns, int stroke, uint color)
    {
        if (count <= 0 || columns <= 0 || pixels.Length % columns != 0 || stroke <= 0 ||
            pixels.Length / columns < stroke) throw new ArgumentException("全览图绘制区域无效。");
        pixels.Clear();
        int height = pixels.Length / columns;
        Fill(pixels, columns, 0, columns, height - stroke, stroke, color);
        int bins = Math.Max(1, columns / (2 * stroke));
        foreach (var ch in channels)
        {
            int previous = 0;
            for (int i = 0; i < bins; i++)
            {
                int next = ch.After((i + 1L) * count / bins);
                if (next > previous)
                {
                    int x = i * columns / bins;
                    Fill(pixels, columns, x, Math.Min(columns, x + stroke), 0, height, color);
                }
                previous = next;
            }
        }
    }

    private static void Fill(Span<uint> pixels, int stride, int from, int to, int y, int rows, uint color)
    {
        if (to <= from) return;
        for (int row = y; row < y + rows; row++)
            pixels.Slice(row * stride + from, to - from).Fill(color);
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
