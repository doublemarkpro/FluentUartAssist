using System.Collections;
using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkWatchFormat { Numeric, Hex, Binary, Scientific, Bytes }

/// <summary>One typed sample. Text and Hex preserve the original value even beyond double precision.
/// Gap marks a discontinuity immediately before this sample, not a missing value at this time.</summary>
public readonly record struct LyLinkWatchPoint(double Seconds, int Channel, string Name, string Type,
    uint Address, string Text, string Hex, double Value, bool Gap = false)
{
    public string Format(LyLinkWatchFormat format)
    {
        if (format == LyLinkWatchFormat.Numeric) return Text;
        if (format == LyLinkWatchFormat.Scientific)
            return decimal.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
                ? integer.ToString("E6", CultureInfo.InvariantCulture)
                : Value.ToString("E6", CultureInfo.InvariantCulture);
        if (format == LyLinkWatchFormat.Bytes) return Hex;

        // RawHex follows the MCU's little-endian address order. Hex/binary show
        // the high bits first, including sign bits and IEEE-754 payloads.
        var bytes = Convert.FromHexString(Hex.Replace(" ", ""));
        Array.Reverse(bytes);
        return format == LyLinkWatchFormat.Binary
            ? string.Join(" ", bytes.Select(b => b.ToString("B8", CultureInfo.InvariantCulture)))
            : "0x" + Convert.ToHexString(bytes);
    }
}

/// <summary>Single-owner history. Equal timestamps are expected for several variables in a read.</summary>
public sealed class LyLinkSeries
{
    private const int MaxPoints = 131072;
    private const int RetentionSeconds = 60;
    private readonly Ring _live = new();
    private LyLinkWatchPoint[]? _frozen;

    public bool Paused => _frozen != null;
    public IReadOnlyList<LyLinkWatchPoint> Points => _frozen ?? (IReadOnlyList<LyLinkWatchPoint>)_live;

    // Keep the live chart indexable without shifting a large buffer on every poll.
    private sealed class Ring : IReadOnlyList<LyLinkWatchPoint>
    {
        private LyLinkWatchPoint[] _data = new LyLinkWatchPoint[128];
        private int _head;
        public int Count { get; private set; }

        public LyLinkWatchPoint this[int index] => (uint)index < Count
            ? _data[(_head + index) % _data.Length] : throw new ArgumentOutOfRangeException(nameof(index));

        public void Push(LyLinkWatchPoint point)
        {
            while (Count > 0 && (Count == MaxPoints || this[0].Seconds < point.Seconds - RetentionSeconds))
            {
                _data[_head] = default;
                _head = (_head + 1) % _data.Length;
                Count--;
            }
            if (Count == _data.Length)
            {
                var next = new LyLinkWatchPoint[2 * Count];
                for (int i = 0; i < Count; i++) next[i] = this[i];
                _data = next;
                _head = 0;
            }
            _data[(_head + Count) % _data.Length] = point;
            Count++;
        }

        public void Clear()
        {
            Array.Clear(_data);
            Count = _head = 0;
        }

        public IEnumerator<LyLinkWatchPoint> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Append(IEnumerable<LyLinkWatchPoint> points)
    {
        double last = _live.Count == 0 ? 0 : _live[^1].Seconds;
        foreach (var point in points)
        {
            if (!double.IsFinite(point.Seconds) || point.Seconds < last || point.Channel < 0)
                throw new ArgumentException("变量采样时间必须非负且单调递增，通道编号不能为负。", nameof(points));
            _live.Push(point);
            last = point.Seconds;
        }
    }

    public void Clear()
    {
        _frozen = null;
        _live.Clear();
    }

    public void Pause(bool hold)
    {
        if (!hold) _frozen = null;
        else _frozen ??= [.. _live];
    }

    public static double WindowStart(IReadOnlyList<LyLinkWatchPoint> data, int seconds, double? requested = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        if (data.Count == 0) return 0;
        double last = Math.Max(0, data[^1].Seconds - seconds);
        return requested is { } start && double.IsFinite(start)
            ? Math.Clamp(start, Math.Min(last, data[0].Seconds), last) : last;
    }

    public LyLinkWatchPoint[] Window(int seconds, double? start = null)
    {
        var data = Points;
        double from = WindowStart(data, seconds, start);
        if (data.Count == 0) return [];
        int first = LowerBound(data, from);
        int end = WindowEnd(data, seconds, from);
        var window = new LyLinkWatchPoint[end - first];
        for (int i = 0; i < window.Length; i++) window[i] = data[first + i];
        return window;
    }

    // Exclusive end index. Keep all channels at the right boundary and avoid
    // losing the last sample when (t - duration) + duration rounds down.
    public static int WindowEnd(IReadOnlyList<LyLinkWatchPoint> data, int seconds, double start) =>
        data.Count == 0 || start >= data[^1].Seconds - seconds
            ? data.Count : LowerBound(data, Math.BitIncrement(start + seconds));

    public static int LowerBound(IReadOnlyList<LyLinkWatchPoint> data, double seconds)
    {
        int lo = 0, hi = data.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (data[mid].Seconds < seconds) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>Snap within one channel. In gaps and outside the recording only real endpoints
    /// within the supplied hit radius can be picked. Never invent a value by interpolation.</summary>
    public static int Nearest(IReadOnlyList<LyLinkWatchPoint> track, double seconds, double radius)
    {
        if (track.Count == 0 || !double.IsFinite(seconds)) return -1;
        int right = LowerBound(track, seconds);
        int a = Math.Max(0, right - 1), b = Math.Min(track.Count - 1, right);
        double da = Math.Abs(track[a].Seconds - seconds), db = Math.Abs(track[b].Seconds - seconds);
        bool leftValid = double.IsFinite(track[a].Value), rightValid = double.IsFinite(track[b].Value);
        if (!leftValid && !rightValid) return -1;
        int nearest = leftValid && (!rightValid || da < db) ? a : b;
        bool separated = a == b || track[b].Gap || !leftValid || !rightValid;
        return separated && Math.Abs(track[nearest].Seconds - seconds) > radius ? -1 : nearest;
    }

    public static string Export(IEnumerable<LyLinkWatchPoint> points, string? source = null)
    {
        if (source is not (null or "SIM" or "SWD")) throw new ArgumentException("未知的采样来源。", nameof(source));
        var csv = new StringBuilder("Time_s,Channel,Name,Type,Address,Text,RawHex,Value,Gap");
        if (source != null) csv.Append(",Source");
        csv.Append("\r\n");
        void Field(string text) => csv.Append('"').Append(text.Replace("\"", "\"\"")).Append("\",");
        // Spreadsheet applications may evaluate quoted identifiers imported from an ELF file.
        // Only guard metadata. Preserve negative measurements and raw data verbatim.
        void Identifier(string text) =>
            Field(text.AsSpan().TrimStart() is ['=' or '+' or '-' or '@', ..] ? "'" + text : text);
        foreach (var point in points)
        {
            csv.Append(CultureInfo.InvariantCulture, $"{point.Seconds:R},{point.Channel},");
            Identifier(point.Name);
            Identifier(point.Type);
            csv.Append(CultureInfo.InvariantCulture, $"0x{point.Address:X8},");
            Field(point.Text);
            Field(point.Hex);
            csv.Append(CultureInfo.InvariantCulture, $"{point.Value:R},{(point.Gap ? 1 : 0)}");
            if (source != null) csv.Append(',').Append(source);
            csv.Append("\r\n");
        }
        return csv.ToString();
    }
}

/// <summary>Finite plot coordinates even for constant, subnormal or opposite-sign extreme readings.</summary>
public readonly record struct LyLinkWatchScale(double Minimum, double Maximum)
{
    public double Fraction(double value)
    {
        if (Minimum == Maximum) return .5;
        double range = Maximum - Minimum;
        return double.IsFinite(range)
            ? (value - Minimum) / range
            : (value * .5 - Minimum * .5) / (Maximum * .5 - Minimum * .5);
    }

    public double Tick(double fraction)
    {
        if (fraction <= 0 || Minimum == Maximum) return Minimum;
        if (fraction >= 1) return Maximum;
        return Math.CopySign(1, Minimum) == Math.CopySign(1, Maximum)
            ? Minimum + (Maximum - Minimum) * fraction
            : Minimum * (1 - fraction) + Maximum * fraction;
    }
}
