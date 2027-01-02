namespace FluentUartAssist.Core;

public sealed record LyLinkServoRange(int Low = 1000, int High = 2000)
{
    public int Duty(int microseconds)
    {
        if (Low < 500 || High > 2500 || Low >= High || Low % 20 != 0 || High % 20 != 0 ||
            microseconds < Low || microseconds > High || microseconds % 20 != 0)
            throw new ArgumentException("行程应为 500–2500 µs 以内、20 µs 的整数倍，最小值须低于最大值。");
        return microseconds / 20;
    }
    public int Center => (Low + (High - Low) / 40 * 20);
}

public sealed record LyLinkPinReading(DateTimeOffset At, byte? Bits, LyLinkPwmSignal? Signal);

public sealed class LyLinkPinReadings
{
    public const int Capacity = 120;
    readonly Queue<LyLinkPinReading> points = [];
    public IReadOnlyCollection<LyLinkPinReading> Points => points;
    public int Total { get; private set; }

    public void Add(LyLinkPinReading point)
    {
        if ((point.Bits == null) == (point.Signal == null) ||
            (points.Count > 0 && (points.Peek().Bits == null) != (point.Bits == null)))
            throw new ArgumentException("本次应使用同一种输入。");
        if (points.Count >= Capacity) points.Dequeue();
        points.Enqueue(point);
        Total++;
    }

    public double?[] Values(int pin)
    {
        LyLinkPinSession.ValidatePin(pin);
        return points.Select(p => p.Bits is byte mask ? (double?)((mask >> pin) & 1) :
            p.Signal is { HasSignal: true } valid ? valid.FrequencyHz : null).ToArray();
    }

    public DateTimeOffset? LastChange(int pin)
    {
        LyLinkPinSession.ValidatePin(pin);
        byte? previous = null;
        DateTimeOffset? last = null;
        foreach (var p in points)
        {
            if (previous is byte a && p.Bits is byte b && ((a ^ b) & (1 << pin)) != 0) last = p.At;
            previous = p.Bits;
        }
        return last;
    }
}
