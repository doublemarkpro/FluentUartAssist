using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkScopeEdge { Continuous, Rising, Falling }
public sealed record LyLinkScopeTrigger(LyLinkScopeEdge Edge, int Channel, double Level, int Depth);
public sealed record LyLinkScopeSample(long Index, double Received, bool Gap, double[] Values);
public readonly record struct LyLinkScopeStats(double Minimum, double Maximum, double Average, double Rms)
{
    public double Span => Maximum - Minimum;
}

/// <summary>Single-reader scope. Never infer the target's sampling rate from a USB arrival time.</summary>
public sealed class LyLinkScope
{
    public const int MaxChannels = 16, Capacity = 32768, MaxLine = 512;
    private const int MaxBatch = 65536;
    private readonly LyLinkScopeSample?[] _ring = new LyLinkScopeSample[Capacity];
    private readonly byte[] _line = new byte[MaxLine];
    private int _length;
    private bool _discard, _gap, _named;
    private string[] _names = [];
    private long _cursor;
    private int? _session;
    public IReadOnlyList<string> Names => _names;
    public LyLinkScopeTrigger Trigger { get; }
    public long? TriggerIndex { get; private set; }
    public long Total { get; private set; }
    public long InvalidLines { get; private set; }
    public string LastRejected { get; private set; } = "";
    public long MissedBlocks { get; private set; }
    public long DroppedBytes { get; private set; }
    public bool Complete { get; private set; }
    public int Count => (int)Math.Min(Total, Capacity);
    public long Oldest => Total - Count;
    public bool WaitingForChannel => Trigger.Edge != LyLinkScopeEdge.Continuous &&
        _names.Length != 0 && Trigger.Channel >= _names.Length;

    public LyLinkScope(LyLinkScopeTrigger trigger, long cursor = 0)
    {
        if (!Enum.IsDefined(trigger.Edge) || !double.IsFinite(trigger.Level) || trigger.Channel is < 0 or >= MaxChannels ||
            trigger.Depth is < 4 or > Capacity || cursor < 0)
            throw new ArgumentOutOfRangeException(nameof(trigger), "示波器触发参数无效。");
        Trigger = trigger;
        _cursor = cursor;
    }

    public void Discontinuity(long lostBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lostBytes);
        DroppedBytes += lostBytes;
        _gap = _discard = true;
        _length = 0;
    }

    // A cursor into the terminal's receive log, independent of pause/export and other subscribers.
    public void Drain(TrafficLog log, double seconds)
    {
        if (Complete) return;
        var read = log.Read(_cursor, 2048);
        int first = read.Entries.Length, bytes = 0;
        while (first > 0)
        {
            var item = read.Entries[first - 1];
            if (item.Direction == Direction.RX && (bytes += item.Bytes.Length) > MaxBatch) break;
            first--;
        }
        long skipped = read.State.LastId - _cursor - (read.Entries.Length - first);
        if (skipped != 0)
        {
            MissedBlocks += Math.Max(0, skipped);
            Discontinuity();
        }
        _cursor = read.State.LastId;
        for (int i = first; i < read.Entries.Length && !Complete; i++)
        {
            var entry = read.Entries[i];
            if (entry.Direction != Direction.RX) continue;
            if (_session.HasValue && _session != entry.Session) Discontinuity();
            _session = entry.Session;
            Push(entry.Bytes, seconds);
        }
    }

    public void Push(ReadOnlySpan<byte> bytes, double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || Total > 0 && seconds < At(Total - 1).Received)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        foreach (byte b in bytes)
        {
            if (Complete) break;
            if (b is 10 or 13)
            {
                if (!_discard && _length != 0) ParseLine(seconds);
                _discard = false;
                _length = 0;
            }
            else if (!_discard)
            {
                if (_length >= MaxLine || b is < 32 and not 9 or > 126)
                {
                    InvalidLines++;
                    LastRejected = (_length >= MaxLine ? "超过 512 字节" : $"非文本字节 0x{b:X2}") + " · " +
                        Encoding.ASCII.GetString(_line, 0, Math.Min(_length, 64));
                    Discontinuity();
                }
                else _line[_length++] = b;
            }
        }
    }

    private void ParseLine(double seconds)
    {
        string line = Encoding.ASCII.GetString(_line, 0, _length).Trim();
        if (line.Length == 0) return;
        var parts = line.Contains(',') ? line.Split(',', StringSplitOptions.TrimEntries)
            : line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > MaxChannels) { Reject("每行最多 16 路"); return; }
        if (_names.Length != 0 && parts.Length != _names.Length)
        { Reject($"应有 {_names.Length} 列，收到 {parts.Length} 列"); return; }
        bool named = parts[0].Contains('=');
        if (_names.Length != 0 && named != _named) { Reject(); return; }
        string[] names = _names.Length == 0 ? new string[parts.Length] : _names;
        var values = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            ReadOnlySpan<char> number = parts[i];
            if (named)
            {
                int split = number.IndexOf('=');
                if (split <= 0) { Reject("缺少名称或等号"); return; }
                var key = number[..split].Trim();
                if (_names.Length == 0)
                {
                    if (key.Length is < 1 or > 24 || !char.IsAsciiLetter(key[0]) ||
                        key.ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_".AsSpan()))
                    { Reject(); return; }
                    names[i] = key.ToString();
                    if (Array.IndexOf(names, names[i], 0, i) >= 0) { Reject("名称重复"); return; }
                }
                else if (!key.SequenceEqual(names[i])) { Reject(); return; }
                number = number[(split + 1)..].Trim();
            }
            else if (_names.Length == 0) names[i] = $"CH{i + 1}";
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                !double.IsFinite(values[i]) || Math.Abs(values[i]) > 1e100)
            { Reject($"第 {i + 1} 列数字无效"); return; }
        }
        _named = named;
        _names = names;
        Add(values, seconds);
        void Reject(string reason = "检查通道名称和顺序")
        {
            InvalidLines++;
            LastRejected = reason + " · " + (line.Length > 80 ? line[..80] + "…" : line);
            _gap = true;
        }
    }

    private void Add(double[] values, double seconds)
    {
        if (Total > 0 && !_gap && TriggerIndex == null && !WaitingForChannel &&
            Trigger.Edge is LyLinkScopeEdge.Rising or LyLinkScopeEdge.Falling)
        {
            double previous = At(Total - 1).Values[Trigger.Channel], current = values[Trigger.Channel];
            if (Trigger.Edge == LyLinkScopeEdge.Rising ? previous < Trigger.Level && current >= Trigger.Level :
                previous > Trigger.Level && current <= Trigger.Level) TriggerIndex = Total;
        }
        _ring[Total % Capacity] = new(Total, seconds, _gap, values);
        _gap = false;
        Total++;
        // Include the crossing sample in the second half of the requested capture.
        Complete = TriggerIndex.HasValue && Total - TriggerIndex.Value >= Trigger.Depth - Trigger.Depth / 2;
    }

    private LyLinkScopeSample At(long index) => _ring[index % Capacity]!;

    public LyLinkScopeSample[] Window(int count, int offsetFromEnd = 0)
    {
        if (count < 1 || offsetFromEnd < 0 || offsetFromEnd > Count) throw new ArgumentOutOfRangeException();
        var result = new LyLinkScopeSample[Math.Min(count, Count - offsetFromEnd)];
        long start = Total - offsetFromEnd - result.Length;
        for (int i = 0; i < result.Length; i++) result[i] = At(start + i);
        return result;
    }

    public static LyLinkScopeStats Measure(ReadOnlySpan<LyLinkScopeSample> points, int channel)
    {
        if (points.IsEmpty) throw new ArgumentException("窗口中没有采样点。");
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity, sum = 0, sum2 = 0;
        foreach (var point in points)
        {
            double v = point.Values[channel];
            lo = Math.Min(v, lo);
            hi = Math.Max(v, hi);
            sum += v;
            sum2 += v * v;
        }
        return new(lo, hi, sum / points.Length, Math.Sqrt(sum2 / points.Length));
    }

    public static string Csv(IReadOnlyList<string> names, IReadOnlyList<LyLinkScopeSample> samples,
        long? triggerIndex, int sampleRate = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleRate);
        var text = new StringBuilder("sample,received_s,gap,trigger");
        if (sampleRate > 0) text.Append(",sample_s");
        foreach (string name in names)
        {
            if (string.IsNullOrEmpty(name) || !char.IsAsciiLetter(name[0]) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new InvalidDataException("示波器通道名不完整。");
            text.Append(',').Append(name);
        }
        text.AppendLine();
        foreach (var sample in samples)
        {
            if (sample.Values.Length != names.Count) throw new InvalidDataException("示波器通道数不一致。");
            text.Append(sample.Index.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(sample.Received.ToString("R", CultureInfo.InvariantCulture)).Append(sample.Gap ? ",1" : ",0")
                .Append(sample.Index == triggerIndex ? ",1" : ",0");
            if (sampleRate > 0) text.Append(',').Append(((double)sample.Index / sampleRate).ToString("R", CultureInfo.InvariantCulture));
            foreach (double v in sample.Values) text.Append(',').Append(v.ToString("R", CultureInfo.InvariantCulture));
            text.AppendLine();
        }
        return text.ToString();
    }
}

public sealed record LyLinkScopeScale(string Unit = "", double? Low = null, double? High = null)
{
    public bool IsValid => Unit is { Length: <= 10 } && !Unit.Any(char.IsControl) &&
        (Low == null && High == null || Low is >= -1e100 && High is <= 1e100 && Low < High);

    public (double Low, double High) Resolve(LyLinkScopeStats stats)
    {
        if (!IsValid) throw new InvalidDataException("请检查通道单位与量程。");
        if (Low is { } low && High is { } high) return (low, high);
        double pad = stats.Span == 0 ? Math.Max(1e-9, Math.Abs(stats.Maximum) * .12) : stats.Span * .08;
        return (stats.Minimum - pad, stats.Maximum + pad);
    }
}

public sealed record LyLinkScopeProfile(string[] Channels, LyLinkScopeScale[] Scales, int Visible, bool Separate)
{
    public void Validate(IReadOnlyList<string> names)
    {
        if (Channels is not { Length: > 0 and <= LyLinkScope.MaxChannels } || !Channels.SequenceEqual(names) ||
            Scales == null || Scales.Length != Channels.Length || Scales.Any(s => s == null || !s.IsValid) ||
            Visible <= 0 || Visible >= 1 << Channels.Length)
            throw new InvalidDataException("显示设置与当前通道不匹配，或量程无效。");
    }
}
