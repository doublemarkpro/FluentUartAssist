using System.Globalization;

namespace FluentUartAssist.Core;

/// <summary>Statistics over actual sample instants. Missing intervals are excluded from all integrals.</summary>
public sealed record LyLinkPowerStats(int Count, int Gaps, double Start, double End, double CoveredSeconds,
    double Minimum, double Maximum, double? Mean, double EnergyMillijoules, double ChargeMillicoulombs)
{
    public double Duration => End - Start;

    public string Csv(int channel)
    {
        string unit = channel switch { 0 => "mA", 1 => "V", 2 => "mW", _ => throw new ArgumentOutOfRangeException(nameof(channel)) };
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{Start:R},{End:R},{CoveredSeconds:R},{Count},{Gaps},{unit},{Minimum:R},{Maximum:R},{Mean:R},{EnergyMillijoules:R},{ChargeMillicoulombs:R}");
        return "Start_s,End_s,Covered_s,Samples,Gaps,Unit,Minimum,Maximum,TimeMean,Energy_mJ,NetCharge_mC\r\n" +
            line + "\r\n";
    }
}

public static class LyLinkPowerAnalysis
{
    public static double Value(LyLinkSample point, int channel) => channel switch
    {
        0 => point.Milliamps, 1 => point.Volts, 2 => point.Milliwatts,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    public static int LowerBound(IReadOnlyList<LyLinkSample> data, double time)
    {
        int lo = 0, hi = data.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (data[mid].Seconds < time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    // Snap to a sample, never to an interpolated point in a data gap.
    public static int Nearest(IReadOnlyList<LyLinkSample> data, double time, double tolerance)
    {
        if (data.Count == 0 || !double.IsFinite(time) || !double.IsFinite(tolerance) || tolerance < 0) return -1;
        int right = LowerBound(data, time);
        int a = Math.Max(0, right - 1), b = Math.Min(data.Count - 1, right);
        int hit = Math.Abs(data[a].Seconds - time) < Math.Abs(time - data[b].Seconds) ? a : b;
        return (a == b || data[b].Gap) && Math.Abs(time - data[hit].Seconds) > tolerance ? -1 : hit;
    }

    // Offset is relative to the latest point; a zero offset follows the live edge.
    public static double End(IReadOnlyList<LyLinkSample> data, double duration, double offset)
    {
        if (duration <= 0 || !double.IsFinite(duration) || !double.IsFinite(offset))
            throw new ArgumentOutOfRangeException(nameof(duration));
        if (data.Count == 0) return 0;
        double end = data[^1].Seconds;
        return Math.Clamp(end - offset, Math.Min(end, data[0].Seconds + duration), end);
    }

    public static LyLinkSample[] Slice(IReadOnlyList<LyLinkSample> data, double a, double b)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b)) throw new ArgumentOutOfRangeException(nameof(a));
        int first = LowerBound(data, Math.Min(a, b));
        int last = LowerBound(data, Math.BitIncrement(Math.Max(a, b)));
        var snapshot = new LyLinkSample[last - first];
        for (int i = 0; i < snapshot.Length; i++) snapshot[i] = data[first + i];
        return snapshot;
    }

    public static LyLinkPowerStats? Measure(IReadOnlyList<LyLinkSample> points, int channel)
    {
        if (points.Count == 0) return null;
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        double energy = 0, charge = 0, integral = 0, covered = 0;
        int gaps = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (!double.IsFinite(p.Seconds) || !double.IsFinite(p.Milliwatts))
                throw new InvalidDataException("采样数据中含无效时间或读数。");
            double value = Value(p, channel);
            min = Math.Min(min, value);
            max = Math.Max(max, value);
            if (i == 0) continue;
            var previous = points[i - 1];
            double dt = p.Seconds - previous.Seconds;
            if (dt < 0) throw new InvalidDataException("采样时间必须按升序排列。");
            if (p.Gap) { gaps++; continue; }
            covered += dt;
            integral += (Value(previous, channel) + value) * .5 * dt;
            energy += (previous.Milliwatts + p.Milliwatts) * .5 * dt;
            charge += (previous.Milliamps + p.Milliamps) * .5 * dt;
        }
        return new(points.Count, gaps, points[0].Seconds, points[^1].Seconds, covered, min, max,
            covered > 0 ? integral / covered : null, energy, charge);
    }

    // A 1 µA knee leaves zero and negative (reverse) current visible.
    public static double SymLog(double milliamps) =>
        Math.CopySign(Math.Log10(1 + Math.Abs(milliamps) * 1000), milliamps);
    public static double Unscale(double value) =>
        Math.CopySign((Math.Pow(10, Math.Abs(value)) - 1) / 1000, value);

    public static double? Hours(LyLinkPowerStats stats, double capacityMah)
    {
        if (stats.CoveredSeconds <= 0 || stats.ChargeMillicoulombs <= 0 ||
            !double.IsFinite(capacityMah) || capacityMah <= 0) return null;
        double hours = capacityMah * stats.CoveredSeconds / stats.ChargeMillicoulombs;
        return double.IsFinite(hours) ? hours : null;
    }

    public static LyLinkSample[] Demo() => Demo(60);

    public static LyLinkSample[] Demo(int seconds)
    {
        if (seconds is < 60 or > 300) throw new ArgumentOutOfRangeException(nameof(seconds));
        var points = new List<LyLinkSample>();
        // Two missing bursts let users verify blank areas, gap counts and covered time.
        for (int i = 0; i <= seconds * 100; i++)
        {
            if (i - (seconds - 60) * 100 is >= 1810 and < 1900 or >= 5530 and < 5590) continue;
            double t = i * .01, phase = t % 2.5;
            double ma = phase switch
            {
                < .18 => 108 * Math.Exp(-phase * 5) + 25,
                < .75 => 22 + 8 * Math.Sin(phase * 53),
                < 1.45 => 8 + 3 * Math.Cos(phase * 78),
                _ => .042 + .005 * Math.Sin(t * 19)
            };
            points.Add(new(t, 3.3 - ma * .00045 + .002 * Math.Cos(t * 7), ma, i - (seconds - 60) * 100 is 1900 or 5590));
        }
        return [.. points];
    }
}
