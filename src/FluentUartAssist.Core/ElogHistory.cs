namespace FluentUartAssist.Core;

// A single writer appends packed triplets (mean, minimum, maximum) for enabled
// inputs only. Published samples and complete summary blocks never change.
public sealed class ElogHistory
{
    private const int PageSize = 4096, Block = 128;
    private readonly bool _volts, _amps;
    private readonly int _width;
    private readonly Page[] _pages;
    private int _count;
    public int Count => Volatile.Read(ref _count);

    private sealed class Page(int width)
    {
        public readonly float[] Samples = new float[PageSize * width];
        public readonly PowerStats[] Summary = new PowerStats[PageSize / Block * 3];
    }

    internal ElogHistory(ElogSettings settings)
    {
        _volts = settings.Voltage;
        _amps = settings.Current;
        _width = _volts && _amps ? 6 : 3;
        _pages = new Page[(settings.Capacity + PageSize - 1) / PageSize];
    }

    internal void Append(ElogSample sample)
    {
        int index = _count;
        var page = _pages[index / PageSize] ??= new Page(_width);
        int offset = index % PageSize * _width;
        if (_volts)
        {
            page.Samples[offset++] = sample.Voltage;
            page.Samples[offset++] = sample.MinimumVoltage;
            page.Samples[offset++] = sample.MaximumVoltage;
        }
        if (_amps)
        {
            page.Samples[offset++] = sample.Current;
            page.Samples[offset++] = sample.MinimumCurrent;
            page.Samples[offset] = sample.PeakCurrent;
        }
        for (int lane = 0; lane < 3; lane++)
            Add(ref page.Summary[index % PageSize / Block * 3 + lane], lane, index, sample);
        Volatile.Write(ref _count, index + 1);
    }

    public ElogSample this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            var data = _pages[index / PageSize].Samples;
            int v = index % PageSize * _width, a = v + _width - 3;
            return new(_volts ? data[v] : float.NaN, _amps ? data[a] : float.NaN,
                _volts ? data[v + 1] : float.NaN, _amps ? data[a + 2] : float.NaN,
                _volts ? data[v + 2] : float.NaN, _amps ? data[a + 1] : float.NaN);
        }
    }

    private static void Add(ref PowerStats stats, int lane, int index, ElogSample sample)
    {
        float mean = sample.Value(lane);
        if (!float.IsFinite(mean)) return;
        if (lane == 0) stats.Add(index, mean, sample.MinimumVoltage, sample.MaximumVoltage);
        else if (lane == 1) stats.Add(index, mean, sample.MinimumCurrent, sample.PeakCurrent);
        else stats.Add(index, mean, float.NaN, float.NaN);
    }

    public PowerStats Summarize(int lane, int first, int last)
    {
        if (lane is < 0 or > 2 || first < 0 || last < first || last >= Count)
            throw new ArgumentOutOfRangeException();
        PowerStats stats = default;
        while (first <= last)
        {
            if (first % Block == 0 && first + Block - 1 <= last)
            {
                stats.Merge(_pages[first / PageSize].Summary[first % PageSize / Block * 3 + lane]);
                first += Block;
            }
            else
            {
                Add(ref stats, lane, first, this[first]);
                first++;
            }
        }
        return stats;
    }

    public ElogMeasurement Measure(int lane, int m1, int m2) =>
        new(this[m1].Value(lane), this[m2].Value(lane), Summarize(lane, Math.Min(m1, m2), Math.Max(m1, m2)));
}

public readonly record struct ElogMeasurement(double M1, double M2, PowerStats Stats)
{
    public double Delta => M2 - M1;
    public double Minimum => double.IsFinite(Stats.PeakLow) ? Stats.PeakLow : Stats.Min;
    public double Maximum => double.IsFinite(Stats.PeakHigh) ? Stats.PeakHigh : Stats.Max;
    public double PeakToPeak => Maximum - Minimum;
}

public readonly record struct ElogViewport(int First, int Last)
{
    public int Span => Last - First;
    public int At(double fraction) => First + (int)Math.Round(Math.Clamp(fraction, 0, 1) * Span);
    public static ElogViewport Latest(int count, int points) => new(Math.Max(0, count - points), count - 1);

    // While recording, zoom changes the moving window's width, not its end time.
    // Remember the requested width even if the first few batches don't fill it yet.
    public int ZoomFollow(double factor, int capacity) => Zoom(factor, 1, capacity).Span + 1;
    public ElogViewport Move(int first, int count)
    {
        int start = Math.Clamp(first, 0, count - Span - 1);
        return new(start, start + Span);
    }

    public ElogViewport Zoom(double factor, double anchor, int count)
    {
        // A wheel step must still work when only two or three points are visible.
        int target = (int)Math.Round(Span * factor);
        if (target == Span) target += Math.Sign(factor - 1);
        int span = Math.Clamp(target, Math.Min(1, count - 1), count - 1);
        var next = new ElogViewport(0, span);
        return next.Move(At(anchor) - next.At(anchor), count);
    }
}

public readonly record struct ElogScale(double Low, double High)
{
    public double Span => High - Low;
    public ElogScale Zoom(double factor, double anchor)
    {
        double size = Math.Clamp(Span * factor, 1e-15, 1e12);
        double low = Low + (Span - size) * anchor;
        return low + size > low ? new(low, low + size) : this;
    }
    public ElogScale Shift(double fraction) => new(Low + Span * fraction, High + Span * fraction);

    public static ElogScale Fit(PowerStats stats)
    {
        if (stats.Valid == 0) return new(0, 1);
        double pad = stats.Min == stats.Max ? Math.Max(1e-9, Math.Abs(stats.Min * .01)) : (stats.Max - stats.Min) * .12;
        return new(stats.Min - pad, stats.Max + pad);
    }
}
