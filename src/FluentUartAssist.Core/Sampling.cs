using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record Field(string Key, string Unit)
{
    public string Label => Unit.Length > 0 ? $"{Key} ({Unit})" : Key;
    internal Func<string, double?> Compile()
    {
        const string number = @"[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?";
        static double? Parse(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            && double.IsFinite(v) && Math.Abs(v) < 1e100 ? v : null;
        if (Key.StartsWith('#'))
        {
            if (!int.TryParse(Key.AsSpan(1), out int column) || column is < 1 or > 1024)
                throw new ArgumentException("列号应为 #1 到 #1024");
            return line =>
            {
                string[] parts = line.Split([',', ';', '\t'], column + 1);
                return parts.Length >= column ? Parse(parts[column - 1]) : null;
            };
        }
        if (string.IsNullOrWhiteSpace(Key) || Key.Length > 32) throw new ArgumentException("请输入 1 至 32 字的字段名");
        var regex = new Regex(@"(?:^|[^\w])" + Regex.Escape(Key) + @"\s*[:=]\s*(" + number + @")(?:$|[^\d.eE])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        return line =>
        {
            var match = regex.Match(line);
            return match.Success ? Parse(match.Groups[1].Value) : null;
        };
    }
}

public sealed record Sample(long Index, DateTime Time, int Session, long FirstId, long LastId,
    double? A, double? B, string Raw);

/// <summary>Split complete lines at byte boundaries. CR and LF are single-byte in both supported encodings.</summary>
public sealed class Sampler
{
    private const int MaxLine = 8192;
    public const int Capacity = 20_000;
    private readonly byte[] _line = new byte[MaxLine];
    private readonly Queue<Sample> _samples = new();
    private readonly Func<string, double?> _a, _b;
    private readonly Encoding _encoding;
    private int _length;
    private bool _skip;
    private TrafficEntry? _last;
    private long _start;
    public Field First { get; }
    public Field Second { get; }
    public long Count { get; private set; }
    public int Oversized { get; private set; }
    public Sample[] Snapshot() => _samples.ToArray();

    public Sampler(Field first, Field second, Charset charset)
    {
        First = first;
        Second = second;
        _a = first.Compile();
        _b = second.Compile();
        _encoding = charset.EncodingFor();
    }

    private long _cursor;
    public long MissedBlocks { get; private set; }

    // Read the whole retained interval, including data buffered while the terminal was visible.
    public void Replay(TrafficLog log)
    {
        var now = DateTime.Now;
        var batch = log.Read(_cursor);
        if (batch.Entries.Length > 0)
        {
            long gap = batch.Entries[0].Id - _cursor - 1;
            if (gap > 0)
            {
                Flush();
                MissedBlocks += Math.Min(gap, batch.State.Evicted);
            }
            foreach (var entry in batch.Entries) Push(entry);
            _cursor = batch.State.LastId;
        }
        FlushIdle(now);
    }

    public void Push(TrafficEntry row, bool useIdleGap = true)
    {
        if (row.Direction != Direction.RX) return;
        if (_last != null && (_last.Session != row.Session || (useIdleGap && (row.Time - _last.Time).TotalMilliseconds > 250)))
            Flush();
        _last = row;
        foreach (byte value in row.Bytes)
        {
            if (value is 10 or 13) { Flush(); continue; }
            if (_skip) continue;
            if (_length == MaxLine) { _skip = true; _length = 0; Oversized++; continue; }
            if (_length == 0) _start = row.Id;
            _line[_length++] = value;
        }
    }

    public void FlushIdle(DateTime now)
    {
        if (_last != null && (now - _last.Time).TotalMilliseconds > 250) Flush();
    }

    public void Flush()
    {
        _skip = false;
        if (_length == 0 || _last == null) return;
        string raw = _encoding.GetString(_line, 0, _length);
        _length = 0;
        if (_samples.Count == Capacity) _samples.Dequeue();
        _samples.Enqueue(new(++Count, _last.Time, _last.Session, _start, _last.Id, _a(raw), _b(raw), raw));
    }

    public string Csv(Sample[] rows)
    {
        static string Protect(string text)
        {
            if (text.TrimStart() is [('=' or '+' or '-' or '@'), ..]) text = "'" + text;
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
        static string Number(double? n) => n?.ToString("R", CultureInfo.InvariantCulture) ?? "";
        var buffer = new StringBuilder($"序号,时间,会话,起始记录,结束记录,{Protect(First.Label)},{Protect(Second.Label)},原文\r\n");
        foreach (var s in rows)
            buffer.Append(CultureInfo.InvariantCulture,
                $"{s.Index},{s.Time:yyyy-MM-dd HH:mm:ss.fff},{s.Session},{s.FirstId},{s.LastId},{Number(s.A)},{Number(s.B)},{Protect(s.Raw)}\r\n");
        return buffer.ToString();
    }
}
