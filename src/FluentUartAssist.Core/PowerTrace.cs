namespace FluentUartAssist.Core;

public sealed record PowerMeasurement(int M1, int M2, double Interval, PowerStats Stats, PowerStats? Power)
{
    public int Count => Math.Abs(M2 - M1) + 1;
    public double Delta => Math.Abs(M2 - M1) * Interval;
    // Each logged mean represents one complete interval, including both cursor samples.
    public double Integral => Stats.Valid == 0 ? double.NaN : Stats.Sum * Interval;
    public double Energy => Power is { Valid: > 0 } p ? p.Sum * Interval : double.NaN;
}

public struct PowerStats
{
    public int Valid { get; private set; }
    public int MinAt { get; private set; }
    public int MaxAt { get; private set; }
    public double Sum { get; private set; }
    private double _mean, _squares, _m2;
    private float _min, _max, _low, _high;
    private bool _hasLow, _hasHigh;
    public readonly double Mean => Valid == 0 ? double.NaN : _mean;
    public readonly double Rms => Valid == 0 ? double.NaN : Math.Sqrt(_squares / Valid);
    public readonly double Deviation => Valid == 0 ? double.NaN : Math.Sqrt(Math.Max(0, _m2 / Valid));
    public readonly double Min => Valid == 0 ? double.NaN : _min;
    public readonly double Max => Valid == 0 ? double.NaN : _max;
    public readonly double PeakLow => _hasLow ? _low : double.NaN;
    public readonly double PeakHigh => _hasHigh ? _high : double.NaN;

    private void Peaks(float low, float high)
    {
        if (float.IsFinite(low) && (!_hasLow || low < _low)) { _low = low; _hasLow = true; }
        if (float.IsFinite(high) && (!_hasHigh || high > _high)) { _high = high; _hasHigh = true; }
    }

    internal void Add(int i, float v, float low, float high)
    {
        Peaks(low, high);
        if (!float.IsFinite(v)) return;
        if (Valid == 0 || v < _min) { _min = v; MinAt = i; }
        if (Valid == 0 || v > _max) { _max = v; MaxAt = i; }
        Sum += v;
        _squares += (double)v * v;
        double delta = v - _mean;
        _mean += delta / ++Valid;
        _m2 += delta * (v - _mean);
    }

    internal void Merge(in PowerStats other)
    {
        Peaks((float)other.PeakLow, (float)other.PeakHigh);
        if (other.Valid == 0) return;
        if (Valid == 0 || other._min < _min) { _min = other._min; MinAt = other.MinAt; }
        if (Valid == 0 || other._max > _max) { _max = other._max; MaxAt = other.MaxAt; }
        double delta = other._mean - _mean;
        int combined = Valid + other.Valid;
        _mean += delta * other.Valid / combined;
        _m2 += other._m2 + delta * delta * Valid * other.Valid / combined;
        Valid = combined;
        Sum += other.Sum;
        _squares += other._squares;
    }
}

public sealed class PowerTrace
{
    private const int Block = 256;
    private readonly PowerStats[] _blocks;
    internal float[] Values { get; }
    internal float[]? Lower { get; }
    internal float[]? Upper { get; }
    public double this[int index] => Values[index];
    public bool HasPeaks => Lower != null;
    public int Slot { get; }
    public string Model { get; }
    public string Unit { get; }
    public double? FixedVoltage { get; private init; }
    public string Key => $"{Slot}-{Unit}";
    public string Label => $"槽 {Slot}  " + (Unit switch { "V" => "电压", "A" => "电流", _ => "功率" }) +
        (FixedVoltage == null ? "" : $" ×{FixedVoltage:G5} V");

    internal PowerTrace(int slot, string model, string unit, float[] values, float[]? low, float[]? high, CancellationToken token)
    {
        (Slot, Model, Unit, Values, Lower, Upper) = (slot, model, unit, values, low, high);
        _blocks = new PowerStats[(values.Length + Block - 1) / Block];
        for (int b = 0; b < _blocks.Length; b++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = b * Block; i < Math.Min((b + 1) * Block, values.Length); i++)
                Add(ref _blocks[b], i);
        }
    }

    private void Add(ref PowerStats stats, int i) =>
        stats.Add(i, Values[i], Lower?[i] ?? float.NaN, Upper?[i] ?? float.NaN);

    // Inclusive ranges. The same cached statistics preserve spikes at every zoom level.
    public PowerStats Summarize(int start, int end)
    {
        if (start < 0 || end >= Values.Length || end < start) throw new ArgumentOutOfRangeException(nameof(start));
        PowerStats result = default;
        while (start <= end && start % Block != 0) Add(ref result, start++);
        while (start + Block - 1 <= end)
        {
            result.Merge(_blocks[start / Block]);
            start += Block;
        }
        while (start <= end) Add(ref result, start++);
        return result;
    }

    public IEnumerable<PowerStats> Buckets(int start, int end, int pixels)
    {
        int length = end - start + 1;
        int n = Math.Clamp(pixels, 1, length);
        for (int b = 0; b < n; b++)
            yield return Summarize(start + (int)((long)b * length / n), start + (int)((long)(b + 1) * length / n) - 1);
    }

    internal static PowerTrace Product(PowerTrace amps, PowerTrace? volts, double? fixedVoltage, CancellationToken token)
    {
        int count = amps.Values.Length;
        var values = new float[count];
        var low = amps.HasPeaks ? new float[count] : null;
        var high = amps.HasPeaks ? new float[count] : null;
        float supply = (float)fixedVoltage.GetValueOrDefault();
        for (int i = 0; i < count; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            values[i] = amps.Values[i] * (volts?.Values[i] ?? supply);
            if (low == null || high == null) continue;
            // Voltage and current extrema need not be simultaneous. These are bounds, not measured peaks.
            float a = amps.Lower![i], b = amps.Upper![i];
            float x = volts?.Lower?[i] ?? supply, y = volts?.Upper?[i] ?? supply;
            low[i] = Math.Min(Math.Min(a * x, a * y), Math.Min(b * x, b * y));
            high[i] = Math.Max(Math.Max(a * x, a * y), Math.Max(b * x, b * y));
        }
        return new PowerTrace(amps.Slot, amps.Model, "W", values, low, high, token) { FixedVoltage = fixedVoltage };
    }
}
