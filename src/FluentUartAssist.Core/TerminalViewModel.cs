namespace FluentUartAssist.Core;

public readonly record struct LogChange(int Removed, LogFragment[] Added);

public sealed class TerminalViewModel
{
    private const int ViewSize = 1500;
    private const int MaxCharacters = 524288;
    private readonly Queue<(TrafficEntry Entry, LogFragment Fragment)> _visible = new();
    private TerminalText _formatter = new(WireFormat.Text, Charset.Utf8, true, new(), null);
    private long _cursor;
    private bool _time = true;
    private TerminalStyle _style = new();
    private Direction? _filter;
    public TrafficLog Log { get; } = new();
    public WireFormat Format { get; private set; }
    public Charset Encoding { get; private set; }
    public bool Paused { get; set; }
    public int Length { get; private set; }
    public string Text => string.Concat(_visible.Select(row => row.Fragment.Text));
    public bool HasRecords => _visible.Count > 0;

    public string Describe(LogState state, bool holding)
    {
        string prefix = Paused ? "已暂停" : holding ? "选区保持中" : "";
        if (prefix.Length > 0) prefix += $" · 新增 {state.LastId - _cursor:N0} 条   ";
        string count = state.Count > _visible.Count && !holding && !Paused
            ? $"最近 {_visible.Count:N0} 条 · 缓冲 {state.Count:N0} 条" : $"{state.Count:N0} 条记录";
        return prefix + count + (state.Evicted == 0 ? "" : $" · 已覆盖 {state.Evicted:N0} 条");
    }

    public LogChange Reformat(WireFormat format, bool time, Charset encoding, TerminalStyle style, Direction? filter)
    {
        Format = format;
        _time = time;
        Encoding = encoding;
        _style = style;
        _filter = filter;
        return Apply(_visible.Select(row => row.Entry).ToArray(), true);
    }

    public LogChange? Refresh()
    {
        if (Paused || _cursor == Log.State.LastId) return null;
        var batch = Log.Read(_cursor, ViewSize);
        if (batch.Entries.Length == 0) return null;
        bool reset = batch.Entries[0].Id > _cursor + 1 || batch.Entries.Length == ViewSize;
        _cursor = batch.State.LastId;
        return Apply(batch.Entries, reset);
    }

    private LogChange Apply(TrafficEntry[] entries, bool reset)
    {
        int before = Length;
        int oldCount = _visible.Count;
        if (reset)
        {
            oldCount = Length = 0;
            _visible.Clear();
            _formatter = new(Format, Encoding, _time, _style, _filter);
        }
        int removed = reset ? before : 0;
        var added = new Queue<LogFragment>();
        foreach (var entry in entries)
        {
            var fragment = _formatter.Append(entry);
            while (_visible.Count >= ViewSize || (_visible.Count > 0 && Length + fragment.Text.Length > MaxCharacters))
            {
                int len = _visible.Dequeue().Fragment.Text.Length;
                Length -= len;
                if (oldCount > 0) { removed += len; oldCount--; }
                else added.Dequeue();
            }
            Length += fragment.Text.Length;
            _visible.Enqueue((entry, fragment));
            added.Enqueue(fragment);
        }
        return new(removed, added.ToArray());
    }

    public void Clear()
    {
        _cursor = Log.Clear();
        Apply([], true);
    }
}
