using System.Numerics;

namespace FluentUartAssist.Core;

public sealed record SampleProfile(int Channels, long Maximum)
{
    public static readonly SampleProfile[] Options =
    [
        new(16, 20_000_000), new(12, 25_000_000), new(6, 50_000_000), new(3, 100_000_000)
    ];

    public long[] Rates => LogicSampling.Rates.Where(hz => hz <= Maximum).ToArray();

    // Channel IDs are physical inputs, not positions in the selected profile.
    public int[] Select(IEnumerable<LogicPin> selected, bool fill)
    {
        var pins = selected.OrderByDescending(p => p.Condition != LogicCondition.Ignore).Select(p => p.Id);
        if (fill) pins = pins.Concat(Enumerable.Range(0, 16));
        return pins.Distinct().Take(Channels).Order().ToArray();
    }
}

// One bit per enabled lane in each half. A column with both levels set contains
// at least one transition, even when a single-sample pulse is far below pixel width.
public sealed record LiveStrip(long Rate, int[] Pins, long First, long End, long Stride, uint[] Columns)
{
    // Full history uses only the populated part of the last bucket, including its newest pulse.
    public bool FullHistory { get; init; }
    public long Span => FullHistory ? Math.Max(1, End - First) : Stride * Columns.Length;

    // Keep the interval the user actually saw. The USB reader can finish additional
    // transfers between the last UI frame and stop. They remain available via overview.
    public LogicViewport StoppedView(long count)
    {
        if (FullHistory || First >= count) return new(0, count);
        long end = Math.Min(count, First + Span);
        return LogicViewport.Fit(count, (First + end) / 2d, end - First);
    }
    public const int MaxScale = 62;
    public static int DefaultScale(long rate) => BitOperations.Log2((ulong)rate);
    public static int ClampScale(int scale) => Math.Clamp(scale, 6, MaxScale);
    public static int Cover(long count) => ClampScale(BitOperations.Log2((ulong)Math.Max(1, count - 1)) + 1);

    // Project both the whole-recording activity map and individual lanes from
    // the same level masks. A boundary between two constant bins is an edge too.
    public void DrawActivity(IEnumerable<int> pins, Span<uint> pixels, int width, int stroke, uint color)
    {
        uint mask = 0;
        foreach (int pin in pins)
        {
            int lane = Array.IndexOf(Pins, pin);
            if (lane >= 0) mask |= 1u << lane;
        }
        pixels.Clear();
        pixels[^(width * stroke)..].Fill(color);
        uint previous = 0;
        for (int i = 0; i < Columns.Length; i++)
        {
            uint bits = Columns[i] | previous;
            previous = Columns[i];
            if ((bits & (bits >> 16) & mask) == 0) continue;
            int x = (int)(i * Stride * width / Span);
            for (int offset = x; offset < pixels.Length; offset += width)
                pixels.Slice(offset, Math.Min(stroke, width - x)).Fill(color);
        }
    }

    public void DrawLane(LogicViewport view, int pin, bool flip, Span<uint> pixels, int width, int stroke, uint color)
    {
        pixels.Clear();
        int lane = Array.IndexOf(Pins, pin);
        if (lane < 0 || view.Left < First || view.Right > End) return;
        int height = pixels.Length / width;
        uint high = 1u << (flip ? lane + 16 : lane), low = 1u << (flip ? lane : lane + 16);
        uint previous = 0;
        for (int x = 0; x < width; x++)
        {
            long start = view.Left - First + x * view.Width / width;
            long last = view.Left - First + ((x + 1L) * view.Width - 1) / width;
            uint bits = 0;
            for (long i = start / Stride; i <= last / Stride; i++) bits |= Columns[i];
            uint levels = bits | previous;
            int from = (levels & high) != 0 ? 0 : height - stroke;
            int to = (levels & low) != 0 ? height : stroke;
            for (int y = from; y < to; y++) pixels[y * width + x] = color;
            previous = bits;
        }
    }

    public void Draw(Span<uint> pixels, int width, int stroke, uint[] colors)
    {
        pixels.Clear();
        int height = pixels.Length / width;
        int used = (int)((End - First + Stride - 1) / Stride);
        double perPixel = Span / (double)Stride / width;
        uint previous = 0;
        for (int x = 0; x < width; x++)
        {
            int start = (int)(x * perPixel);
            if (start >= used) break;
            int end = x == width - 1 ? used : Math.Min(used, Math.Max(start + 1, (int)((x + 1) * perPixel)));
            uint bits = Columns[start];
            for (int i = start + 1; i < end; i++) bits |= Columns[i];
            for (int lane = 0; lane < Pins.Length; lane++)
            {
                int top = height * lane / Pins.Length;
                int bottom = height * (lane + 1) / Pins.Length;
                int pad = (bottom - top) / 5;
                int hi = top + pad, lo = bottom - pad;
                uint high = 1u << lane, low = high << 16;
                bool transition = ((bits & high) != 0 && (previous & low) != 0) ||
                                  ((bits & low) != 0 && (previous & high) != 0);
                int from = transition || (bits & high) != 0 ? hi : Math.Max(hi, lo - stroke);
                int until = transition || (bits & low) != 0 ? lo : Math.Min(lo, hi + stroke);
                for (int y = from; y < until; y++) pixels[y * width + x] = colors[lane];
            }
            previous = bits;
        }
    }
}

public sealed partial class LogicSampler
{
    private const int WidthBits = 11;
    private const int StripWidth = 1 << WidthBits;
    private const int HistorySize = StripWidth * 2;
    // Each level stores complete, aligned groups of 64, 128, 256, ... samples.
    // The producer alone touches this history. UI snapshots have a fixed upper bound.
    private readonly uint[][] _levels = Enumerable.Range(0, LiveStrip.MaxScale - WidthBits - 6 + 1)
        .Select(_ => new uint[HistorySize]).ToArray();

    private void AppendLevels(uint levels)
    {
        long group = Received >> 6;
        foreach (var layer in _levels)
        {
            int index = (int)(group & (HistorySize - 1));
            layer[index] = levels;
            if ((group & 1) == 0) break;
            levels |= layer[index - 1];
            group >>= 1;
        }
    }

    public LiveStrip Live(int scale, bool fullHistory = false)
    {
        long span = 1L << (fullHistory ? LiveStrip.Cover(Received) : LiveStrip.ClampScale(scale));
        int width = (int)Math.Min(StripWidth, span);
        long step = span / width;
        long first = Math.Max(0, (Received + step - 1) / step - width) * step;
        var columns = new uint[width];
        if (step < 64)
        {
            ulong mask = (1UL << (int)step) - 1;
            for (int i = 0; i < width && first + i * step < Received; i++)
            {
                long sample = first + i * step;
                int row = (int)((sample >> 6) % _rows);
                for (int lane = 0; lane < _pins.Length; lane++)
                {
                    ulong bits = (_ring[lane][row] >> (int)(sample & 63)) & mask;
                    if (bits != 0) columns[i] |= 1u << lane;
                    if (bits != mask) columns[i] |= 1u << (lane + 16);
                }
            }
        }
        else
        {
            int level = BitOperations.Log2((ulong)step) - 6;
            long group = first / step;
            int complete = (int)((Received - first) / step);
            for (int i = 0; i < complete; i++)
                columns[i] = _levels[level][(group + i) & (HistorySize - 1)];
            // Assemble the in-progress rightmost column from smaller, completed groups.
            long tail = first + complete * step;
            for (int l = level - 1; tail < Received && l >= 0; l--)
            {
                long size = 64L << l;
                if (Received - tail < size) continue;
                columns[complete] |= _levels[l][tail / size & (HistorySize - 1)];
                tail += size;
            }
        }
        return new(_settings.Rate, _pins, first, Received, step, columns) { FullHistory = fullHistory };
    }
}
