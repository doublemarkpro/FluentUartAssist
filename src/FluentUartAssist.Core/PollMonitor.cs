using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

// One connection, one outstanding request. All times are monotonic milliseconds.
public sealed class PollSchedule
{
    private sealed class Slot(PollGroup config)
    {
        public PollGroup Config = config;
        public bool Paused, Manual, Offline;
        public long Due, Failures, LastStart = -1;
        public int Retry;
    }

    private readonly Slot[] _slots;
    private long _available;
    public PollSchedule(IEnumerable<int> periods) : this(periods.Select(period => new PollGroup { Period = period }), false) { }

    public static PollSchedule Create(IEnumerable<PollGroup> groups) => new(groups, true);
    private PollSchedule(IEnumerable<PollGroup> groups, bool validate)
    {
        _slots = groups.Select(g => new Slot(g) { Paused = !g.Enabled }).ToArray();
        if (!_slots.Any(s => !s.Paused) || _slots.Any(s => s.Config.Period < 1))
            throw new ArgumentException("请先启用读取组。");
        if (validate) foreach (var s in _slots) s.Config.Validate();
    }

    public bool Paused(int index) => _slots[index].Paused;
    public bool Offline(int index) => _slots[index].Offline;
    public int Retry(int index) => _slots[index].Retry;
    public void Request(int index) => _slots[index].Manual = true;
    public void Pause(int index, bool pause)
    {
        var slot = _slots[index];
        slot.Paused = pause;
        slot.Manual = false;
        slot.Retry = 0;
        if (!pause) slot.Due = 0;
    }

    public (int Index, int Delay) Next(long now)
    {
        int selected = -1;
        long earliest = long.MaxValue, best = long.MaxValue;
        for (int i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Manual) return (i, (int)Math.Max(0, _available - now));
            if (slot.Paused) continue;
            earliest = Math.Min(earliest, slot.Due);
            // A bounded advantage allows an overdue low-priority group to catch up.
            long rank = slot.Due - slot.Config.Priority * 25L;
            if (slot.Due <= now && rank < best) { selected = i; best = rank; }
        }
        if (selected >= 0) return (selected, (int)Math.Max(0, _available - now));
        if (earliest == long.MaxValue) return (-1, 100);
        return (Array.FindIndex(_slots, s => !s.Paused && s.Due == earliest), (int)(Math.Max(earliest, _available) - now));
    }

    public (int Index, int Delay) Take(long elapsed)
    {
        var next = Next(elapsed);
        if (next.Index >= 0) Begin(next.Index, elapsed + next.Delay);
        return next;
    }

    public long? Begin(int index, long started)
    {
        var slot = _slots[index];
        long? period = slot.LastStart < 0 ? null : started - slot.LastStart;
        slot.LastStart = started;
        slot.Manual = false;
        slot.Due = started + slot.Config.Period;
        return period;
    }

    public void Complete(int index, long finished, Exception? error)
    {
        var s = _slots[index];
        var config = s.Config;
        _available = finished + config.Gap;
        if (error == null || error is DeviceException { Code: not 6 })
        {
            s.Failures = s.Retry = 0;
            s.Offline = false;
            return;
        }
        if (!s.Paused && !s.Offline && s.Retry < config.Retries)
        {
            s.Retry++;
            s.Due = finished;
            return;
        }
        s.Retry = 0;
        if (error is DeviceException) { s.Failures = 0; s.Offline = false; return; }
        if (++s.Failures >= config.FailureLimit && config.FailureLimit > 0)
        {
            s.Offline = true;
            s.Due = Math.Max(s.Due, finished + config.ProbePeriod);
        }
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

    public PollCsv(string path, bool protocol = false)
    {
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 16384, true);
        _write = Task.Run(async () =>
        {
            await using var file = new StreamWriter(stream, new UTF8Encoding(true));
            await file.WriteLineAsync(protocol ? "时间,帧HEX,状态,字段,原始HEX,数值,单位,字段状态,分支" : "时间,数据源,读取组,站号,功能码,起始地址,字段,字节偏移,类型,字节序,原始HEX,数值,单位,状态");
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

    public void Append(WireFrame frame)
    {
        if (_write.IsCompleted) { _write.GetAwaiter().GetResult(); throw new IOException("CSV 记录已停止。"); }
        var rows = new StringBuilder();
        string head = $"{frame.Time:yyyy-MM-dd HH:mm:ss.fff},{Packet.FormatHex(frame.Bytes)},{frame.Status},";
        string layout = Cell(frame.Layout?.Name ?? "");
        if (frame.Values.Length == 0) rows.AppendLine(head + ",,,,," + layout);
        foreach (var v in frame.Values)
        {
            rows.AppendLine($"{head}{Cell(v.Name)},{v.Raw},{Cell(v.Text)},{Cell(v.Unit)},{Cell(v.Status)},{layout}");
            head = $"{frame.Time:yyyy-MM-dd HH:mm:ss.fff},,{frame.Status},";
        }
        if (!_lines.Writer.TryWrite(rows.ToString())) throw new IOException("CSV 写入速度不足，已停止记录。");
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
