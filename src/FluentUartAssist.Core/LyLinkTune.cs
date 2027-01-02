using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkTuneValue(string Name, int Value, int? Minimum, int? Maximum, long Updated)
{
    public bool Writable => Minimum < Maximum && Value >= Minimum && Value <= Maximum;
    public bool Fresh(long now) => now >= Updated && now - Updated < LyLinkTune.FreshMs;
    public string Range => Minimum < Maximum ? $"{Minimum} … {Maximum}" : "只读";
}

public sealed class LyLinkTuneWrite
{
    internal LyLinkTuneWrite(LyLinkTune owner, long grant, LyLinkTuneValue prior, int value)
    {
        Owner = owner;
        Grant = grant;
        Prior = prior;
        Value = value;
    }

    internal LyLinkTune Owner { get; }
    internal long Grant { get; }
    public LyLinkTuneValue Prior { get; }
    public int Value { get; }
    public string Command => FormattableString.Invariant($"@LY1,W,{Prior.Name},{Value}\n");
}

public enum LyLinkTuneResult { Idle, Pending, Matched, Unknown }

/// <summary>One source and one stream generation. Only exact, complete @LY1 V lines affect values.</summary>
public sealed class LyLinkTune
{
    public const int FreshMs = 3000;
    private readonly Dictionary<string, LyLinkTuneValue> values = new(StringComparer.Ordinal);
    private readonly byte[] buffer = new byte[96];
    private readonly Queue<LyLinkTuneValue> history = [];
    private int used;
    private bool discard;
    private long grant, sentAt;
    private LyLinkTuneWrite? pending;
    public bool Armed { get; private set; }
    public int Rejected { get; private set; }
    public int Revision { get; private set; }
    public long Count { get; private set; }
    readonly Queue<(string Name, int Target, long Sent)> commands = [];
    readonly Queue<long> breaks = [];
    public IReadOnlyList<(string Name, int Target, long Sent)> Commands => commands.ToArray();
    public LyLinkWatchPoint[] Trend(string name, double scale)
    {
        var values = history.Where(x => x.Name == name).ToArray();
        if (values.Length == 0) return [];
        long zero = values[0].Updated, previous = zero;
        var result = new List<LyLinkWatchPoint>();
        foreach (var p in values)
        {
            bool gap = p.Updated - previous >= FreshMs || breaks.Any(t => t >= previous && t < p.Updated);
            result.Add(new((p.Updated - zero) / 1000d, 0, name, "Int32 × " + scale.ToString(CultureInfo.InvariantCulture),
                0, (p.Value * scale).ToString("G8", CultureInfo.InvariantCulture), "", p.Value * scale, gap));
            previous = p.Updated;
        }
        foreach (var c in commands.Where(c => c.Name == name && c.Sent >= zero))
        {
            double y = c.Target * scale;
            result.Add(new((c.Sent - zero) / 1000d, 1, "目标", "Int32", 0, y.ToString("G8", CultureInfo.InvariantCulture), "", y, true));
            var match = values.FirstOrDefault(v => v.Updated >= c.Sent && v.Updated - c.Sent < FreshMs && v.Value == c.Target);
            double end = ((match?.Updated ?? Math.Min(c.Sent + FreshMs, previous)) - zero) / 1000d;
            result.Add(result[^1] with { Seconds = Math.Max(result[^1].Seconds, end), Gap = false });
        }
        return result.OrderBy(v => v.Seconds).ToArray();
    }
    public IReadOnlyCollection<LyLinkTuneValue> Values => values.Values;
    public LyLinkTuneValue? Get(string name) => values.GetValueOrDefault(name);
    public LyLinkTuneResult Result { get; private set; }
    public string Feedback { get; private set; } = "";

    public void Authorize(bool allow)
    {
        if (Armed == allow) return;
        Armed = allow;
        grant++;
        Revision++;
    }

    private void Unknown(string why)
    {
        pending = null;
        Result = LyLinkTuneResult.Unknown;
        Feedback = why;
        Authorize(false);
        Revision++;
    }

    public void Discontinuity()
    {
        if (history.Count > 0)
        {
            if (breaks.Count >= 64) breaks.Dequeue();
            breaks.Enqueue(history.Last().Updated);
        }
        used = 0;
        discard = true; // Drop the unfinished line on either side of a gap.
        values.Clear();
        Authorize(false);
        grant++;
        if (pending != null) Unknown("接收发生间断，无法确认上次操作。请核对设备。");
        else if (Result == LyLinkTuneResult.Matched) { Result = LyLinkTuneResult.Idle; Feedback = ""; }
        Revision++;
    }

    public void Expire(long now)
    {
        if (pending != null && (now < sentAt || now - sentAt >= FreshMs))
            Unknown("3 秒内未读回相同的值。请核对设备状态，不会自动重发。");
        if (Armed && !values.Values.Any(v => v.Writable && v.Fresh(now))) Authorize(false);
    }

    public void Feed(ReadOnlySpan<byte> bytes, long now)
    {
        Expire(now);
        foreach (byte b in bytes)
        {
            if (b == 10)
            {
                if (!discard)
                {
                    int n = used - (used > 0 && buffer[used - 1] == 13 ? 1 : 0);
                    ReadLine(buffer.AsSpan(0, n), now);
                }
                discard = false;
                used = 0;
            }
            else if (!discard)
            {
                if (used == buffer.Length || b == 0 || b > 127)
                {
                    if (buffer.AsSpan(0, used).StartsWith("@LY1,V,"u8)) Reject();
                    discard = true;
                }
                else buffer[used++] = b;
            }
        }
    }

    private void Reject()
    {
        Rejected++;
        // A damaged V line might have revoked the range of any key. Do not let an old
        // writable value survive re-authorisation. Keep completed history for export.
        if (pending != null) Unknown("参数行无效，无法确认上次操作。");
        Discontinuity();
    }

    private static bool Integer(string input, out int result)
    {
        result = 0;
        if (input.Length == 0) return false;
        int first = input[0] == '-' ? 1 : 0;
        return input.Length > first && input.AsSpan(first).IndexOfAnyExceptInRange('0', '9') < 0 &&
            int.TryParse(input, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
    }

    private void ReadLine(ReadOnlySpan<byte> line, long now)
    {
        if (!line.StartsWith("@LY1,V,"u8)) return;
        string[] fields = Encoding.ASCII.GetString(line).Split(',');
        string key = fields[2];
        if (fields.Length is not (4 or 6) || key.Length is < 1 or > 31 || char.IsAsciiDigit(key[0]) ||
            key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || !Integer(fields[3], out int value))
        { Reject(); return; }
        int? low = null, high = null;
        if (fields.Length == 6)
        {
            if (!Integer(fields[4], out var min) || !Integer(fields[5], out var max)) { Reject(); return; }
            low = min;
            high = max;
        }
        if (!values.TryGetValue(key, out var old))
        {
            if (values.Count >= 32) { Rejected++; return; }
            Revision++;
        }
        var next = new LyLinkTuneValue(key, value, low, high, now);
        if (old != null && (old.Writable && !old.Fresh(now) || low != old.Minimum || high != old.Maximum || next.Writable != old.Writable))
        {
            Authorize(false);
            grant++;
            Revision++;
        }
        values[key] = next;
        if (history.Count >= 4096) history.Dequeue();
        history.Enqueue(next);
        Count++;
        if (pending is not { } write || key != write.Prior.Name) return;
        if (write.Prior.Minimum != low || write.Prior.Maximum != high || !next.Writable)
        { Unknown($"{key} 的范围或权限已变化，请核对目标实际值。"); return; }
        if (value == write.Value && now >= sentAt)
        {
            pending = null;
            Result = LyLinkTuneResult.Matched;
            Feedback = $"目标已上报   {key} = {value}";
            Revision++;
        }
    }

    public LyLinkTuneWrite Prepare(string name, int value, long now)
    {
        Expire(now);
        if (!Armed) throw new InvalidOperationException("尚未授权本次会话写入。");
        if (pending != null) throw new InvalidOperationException("请先等待上一条指令的回读。");
        if (!values.TryGetValue(name, out var item) || !item.Fresh(now) || !item.Writable)
            throw new InvalidOperationException("参数只读、未上报或已过期。");
        if (value < item.Minimum || value > item.Maximum) throw new ArgumentOutOfRangeException(nameof(value), "新值超出目标声明的范围。");
        if (value == item.Value) throw new InvalidOperationException("参数值没有变化，无需发送。");
        return new(this, grant, item, value);
    }

    public byte[] Validate(LyLinkTuneWrite write, long now)
    {
        var current = Prepare(write.Prior.Name, write.Value, now);
        if (write.Owner != this || write.Grant != grant || current.Prior != write.Prior with { Updated = current.Prior.Updated })
            throw new InvalidOperationException("参数、授权或数据来源已变化，请重新确认。");
        return Encoding.ASCII.GetBytes(write.Command);
    }

    public void Sent(LyLinkTuneWrite write, int accepted, long now)
    {
        if (write.Owner != this || pending != null || write.Grant != grant)
            throw new InvalidOperationException("写入会话已经失效。");
        grant++; // One confirmation is consumed exactly once, including a short write.
        if (accepted != write.Command.Length)
        { Unknown("指令发送长度未确认，请核对设备，未自动重发。"); return; }
        discard = discard || used != 0;
        used = 0;
        if (commands.Count >= 128) commands.Dequeue();
        commands.Enqueue((write.Prior.Name, write.Value, now));
        pending = write;
        sentAt = now;
        Result = LyLinkTuneResult.Pending;
        Feedback = $"已发送   {write.Prior.Name} = {write.Value}   ·   等待设备回读";
        Revision++;
    }

    public string Csv()
    {
        var result = new StringBuilder("相对时间(ms),名称,值,下限,上限,可写范围有效\r\n");
        long first = history.Count == 0 ? 0 : history.Peek().Updated;
        foreach (var p in history)
            result.AppendLine(FormattableString.Invariant($"{p.Updated - first},{p.Name},{p.Value},{p.Minimum},{p.Maximum},{(p.Writable ? 1 : 0)}"));
        return result.ToString();
    }
}
