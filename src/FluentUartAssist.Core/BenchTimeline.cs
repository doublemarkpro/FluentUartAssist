namespace FluentUartAssist.Core;

public sealed record TimeReference(double LogicMs, double PowerSeconds);

// Logic is the common clock. Keep fractional coordinates up to the point where a
// measured sample is requested. Never stretch the available power data to fill a view.
public sealed class BenchTimeline
{
    public TimeReference Reference { get; }
    public long Rate { get; }
    public long Samples { get; }
    public double Interval { get; }
    public int Count { get; }
    private double Origin => Reference.LogicMs * Rate / 1000;

    public BenchTimeline(long rate, long samples, double interval, int count, TimeReference reference)
    {
        if (rate <= 0 || samples <= 0 || count <= 0 || interval is not (>= 1e-12 and <= 86400) ||
            !(reference.LogicMs >= 0 && reference.LogicMs <= samples * 1000d / rate) ||
            !(reference.PowerSeconds >= 0 && reference.PowerSeconds / interval <= count - 1 + 1e-7))
            throw new ArgumentException("参考点超出采集范围，请检查毫秒、秒及最后一个采样时间。");
        Rate = rate;
        Samples = samples;
        Interval = interval;
        Count = count;
        Reference = reference;
    }

    public double PowerSeconds(double sample) => Reference.PowerSeconds + (sample - Origin) / Rate;
    public double LogicSample(double seconds) => Origin + (seconds - Reference.PowerSeconds) * Rate;
    public double PowerPosition(int index) => LogicSample(index * Interval);

    public int? Marker(long sample)
    {
        if (sample < 0 || sample > Samples) return null;
        double index = PowerSeconds(sample) / Interval;
        if (index < -1e-7 || index > Count - 1 + 1e-7) return null;
        return (int)Math.Round(index);
    }

    public long? Cursor(int index)
    {
        if (index < 0 || index >= Count) return null;
        double sample = PowerPosition(index);
        return sample >= -.0001 && sample <= Samples + .0001 ? (long)Math.Round(sample) : null;
    }

    // Include only samples whose timestamps actually fall inside the selection.
    public (int First, int Last)? PowerRange(long a, long b)
    {
        long start = Math.Max(0, Math.Min(a, b)), stop = Math.Min(Samples, Math.Max(a, b));
        if (stop < start) return null;
        double low = Math.Ceiling(PowerSeconds(start) / Interval - 1e-7);
        double high = Math.Floor(PowerSeconds(stop) / Interval + 1e-7);
        double first = Math.Max(0, low), last = Math.Min(Count - 1, high);
        if (last < first) return null;
        return ((int)first, (int)last);
    }

    public LogicViewport? LogicRange(int first, int last)
    {
        int start = Math.Max(0, Math.Min(first, last)), stop = Math.Min(Count - 1, Math.Max(first, last));
        if (stop < start) return null;
        double a = Math.Max(0, PowerPosition(start)), b = Math.Min(Samples, PowerPosition(stop));
        if (a > b + .0001) return null;
        return LogicViewport.Fit(Samples, (a + b) / 2, b - a);
    }
}
