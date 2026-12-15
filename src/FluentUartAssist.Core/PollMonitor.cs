using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

// Earliest due group first. Late responses skip missed periods instead of queuing catch-up bursts.
public sealed class PollSchedule
{
    private readonly int[] _periods;
    private readonly long[] _next;
    public PollSchedule(IEnumerable<int> periods)
    {
        _periods = periods.ToArray();
        if (_periods.Length == 0 || _periods.Any(p => p < 1)) throw new ArgumentException("请先启用读取组。");
        _next = new long[_periods.Length];
    }

    public (int Index, int Delay) Take(long elapsed)
    {
        int index = Array.IndexOf(_next, _next.Min());
        long start = Math.Max(elapsed, _next[index]);
        _next[index] = start + _periods[index];
        return (index, (int)(start - elapsed));
    }
}

public sealed record TrendPoint(DateTime Time, double Value);

public sealed class PollMonitor
{
    private readonly Dictionary<string, Queue<TrendPoint>> _history = [];
    private readonly Dictionary<string, string> _active = [];
    private readonly Queue<string> _events = [];
    public int Alarms => _active.Count;
    public IEnumerable<string> Events => _events.Reverse();
    public TrendPoint[] Trend(string name) => _history.TryGetValue(name, out var points) ? points.ToArray() : [];

    public void Append(DateTime time, IEnumerable<DecodedValue> values)
    {
        foreach (var item in values)
        {
            if (item.Number is not { } n) continue;
            if (!_history.TryGetValue(item.Name, out var points)) _history.Add(item.Name, points = new());
            if (points.Count >= 600) points.Dequeue();
            points.Enqueue(new(time, n));
            string status = item.Status;
            if (_active.GetValueOrDefault(item.Name, "正常") == status) continue;
            if (status == "正常") { _active.Remove(item.Name); status = "恢复"; }
            else _active[item.Name] = status;
            if (_events.Count >= 200) _events.Dequeue();
            _events.Enqueue($"{time:HH:mm:ss.fff}   {item.Name}   {status}   {item.Text} {item.Unit}");
        }
    }
}

public sealed class PollCsv : IAsyncDisposable
{
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(256);
    private readonly Task _write;

    public PollCsv(string path)
    {
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 16384, true);
        _write = Task.Run(async () =>
        {
            await using var file = new StreamWriter(stream, new UTF8Encoding(true));
            await file.WriteLineAsync("时间,数据源,读取组,站号,功能码,起始地址,字段,字节偏移,类型,字节序,原始HEX,数值,单位,状态");
            await foreach (string batch in _lines.Reader.ReadAllAsync())
            {
                await file.WriteAsync(batch);
                await file.FlushAsync();
            }
        });
    }

    private static string Cell(string s)
    {
        string clean = s.Replace('\0', ' ').Replace("\"", "\"\"");
        if (clean.TrimStart().FirstOrDefault() is '=' or '@' or '-' or '+' &&
            !double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) clean = "'" + clean;
        return "\"" + clean + "\"";
    }

    public void Append(DateTime time, PollGroup group, byte[]? bytes, string? failure = null, string source = "")
    {
        if (_write.IsCompleted) { _write.GetAwaiter().GetResult(); throw new IOException("CSV 记录已停止。"); }
        var rows = new StringBuilder();
        string prefix = $"{time:yyyy-MM-dd HH:mm:ss.fff},{Cell(source)},{Cell(group.Name)},{group.Unit},{group.Function:X2},{group.Address},";
        if (failure != null || bytes == null || group.Fields.Length == 0)
            rows.AppendLine($"{prefix},,,,{(bytes == null ? "" : Packet.FormatHex(bytes))},,,{Cell(failure ?? "正常")}");
        else foreach (var f in group.Fields)
        {
            var v = f.Decode(bytes);
            rows.AppendLine($"{prefix}{Cell(v.Name)},{f.ByteOffset},{f.Type},{f.Layout},{v.Raw},{Cell(v.Text)},{Cell(v.Unit)},{Cell(v.Status)}");
        }
        if (!_lines.Writer.TryWrite(rows.ToString())) throw new IOException("CSV 写入速度不足，已停止记录。");
    }

    public async ValueTask DisposeAsync()
    {
        _lines.Writer.TryComplete();
        await _write.ConfigureAwait(false);
    }
}
