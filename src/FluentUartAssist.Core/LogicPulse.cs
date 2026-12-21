namespace FluentUartAssist.Core;

// Bounds are actual transitions. The capture boundary is never a synthetic edge.
public readonly record struct LogicPulse(int Pin, long Start, long End, bool High, long? OtherWidth)
{
    public long Width => End - Start;
    public long? HighWidth => High ? Width : OtherWidth;
    public long? LowWidth => High ? OtherWidth : Width;
    public long? Period => Width + OtherWidth;
    public double? Duty => 100d * HighWidth / Period;
    public double? Frequency(long rate) => (double)rate / Period;

    public static LogicPulse? At(LogicChannel channel, long sample, bool flip = false)
    {
        int after = channel.After(sample);
        var edges = channel.Edges;
        if (after == 0 || after == edges.Length) return null;
        // Prefer the following half-cycle. At the last full pulse use the preceding one.
        long? other = after + 1 < edges.Length ? edges[after + 1] - edges[after] :
            after >= 2 ? edges[after - 1] - edges[after - 2] : null;
        return new(channel.Id, edges[after - 1], edges[after], channel.Initial ^ flip ^ ((after & 1) != 0), other);
    }

    public static string Duration(long samples, long rate)
    {
        double t = (double)samples / rate;
        return t switch
        {
            < .000001 => $"{t * 1e9:0.####} ns",
            < .001 => $"{t * 1e6:0.####} µs",
            < 1 => $"{t * 1e3:0.####} ms",
            _ => $"{t:0.######} s"
        };
    }

    public string Describe(long rate)
    {
        string Span(long? samples) => samples.HasValue ? Duration(samples.Value, rate) : "—";
        string timing = Frequency(rate) switch
        {
            null => "仅有一个完整脉冲",
            >= 1e6 and double f => $"{f / 1e6:0.####} MHz",
            >= 1e3 and double f => $"{f / 1e3:0.####} kHz",
            double f => $"{f:G6} Hz"
        };
        if (Period.HasValue) timing += $"   ·   占空比 {Duty:0.##}%\n周期 {Span(Period)}   ·   {Period:N0} 点";
        return $"{timing}\n高 {Span(HighWidth)}   ·   低 {Span(LowWidth)}";
    }
}

public sealed class MarkerHistory
{
    private const int Limit = 64;
    private readonly List<TimeMarkers> _undo = [];
    public bool CanUndo => _undo.Count > 0;
    public void Reset() => _undo.Clear();

    public void Remember(TimeMarkers before, TimeMarkers after)
    {
        if (before == after || before.Items.SequenceEqual(after.Items) && before.Groups.SequenceEqual(after.Groups)
            && before.Start == after.Start && before.End == after.End) return;
        if (_undo.Count >= Limit) _undo.RemoveAt(0);
        _undo.Add(before);
    }

    public TimeMarkers Undo(TimeMarkers current)
    {
        if (!CanUndo) return current;
        var last = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return last;
    }
}
