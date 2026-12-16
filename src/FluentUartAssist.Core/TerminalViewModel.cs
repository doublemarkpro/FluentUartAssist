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
    public TerminalStyle Style => _style;
    public bool Paused { get; set; }
    public int Length { get; private set; }
    public string Text => string.Concat(_visible.Select(row => row.Fragment.Text));
    public bool HasRecords => _visible.Count > 0;

    public string Describe(LogState state, bool holding)
    {
        string prefix = Paused ? "已暂停" : holding ? "选区保持中" : "";
        if (Paused) prefix += $" · 新增 {state.LastId - _cursor:N0} 条";
        if (prefix.Length > 0) prefix += "   ";
        string count = state.Count > _visible.Count && !holding && !Paused
            ? $"最近 {_visible.Count:N0} 条 · 缓冲 {state.Count:N0} 条" : $"{state.Count:N0} 条记录";
        return prefix + count + (state.Evicted == 0 ? "" : $" · 已覆盖 {state.Evicted:N0} 条");
    }

    public LogChange Reformat(WireFormat format, bool time, Charset encoding, TerminalStyle style, Direction? filter)
    {
        _layoutCost = ScreenOffset = _hiddenAfter = 0;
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

    // RichEdit reflows the whole document when a paragraph is added. Keep a smaller live
    // tail in the control. The full searchable/copyable text and the byte ring stay independent.
    public int ScreenOffset { get; private set; }
    public int ScreenLength => Length - ScreenOffset - _hiddenAfter;
    public bool HasNewerRows => _hiddenAfter > 0;
    private int _hiddenAfter;
    private int _layoutCost;
    private static int Cost(LogFragment row) => row.Text.Length + 32 * row.Text.AsSpan().Count('\r');

    public LogChange Project(LogChange change, bool follow, bool reset = false)
    {
        const int high = 32768, low = 16384;
        if (reset) _layoutCost = ScreenOffset = _hiddenAfter = 0;
        if (HasNewerRows)
        {
            // A search or a scroll can leave a window in the middle of history.
            // Incoming bytes still enter the buffer, not the middle of that window.
            int added = change.Added.Sum(f => f.Text.Length);
            int before = ScreenLength + change.Removed - added;
            _hiddenAfter += added;
            ScreenOffset = Math.Max(0, ScreenOffset - change.Removed);
            if (!follow && ScreenLength > 0) return new(before - ScreenLength, []);
            return WindowAround(Length) with { Removed = before };
        }
        int removed = Math.Max(0, change.Removed - ScreenOffset);
        ScreenOffset = Math.Max(0, ScreenOffset - change.Removed);
        _layoutCost = Math.Max(0, _layoutCost - removed) + change.Added.Sum(Cost);
        if (!follow || _layoutCost <= high) return new(removed, change.Added);

        int chars = 0, cost = 0, count = 0;
        foreach (var row in _visible.Reverse())
        {
            chars += row.Fragment.Text.Length;
            cost += Cost(row.Fragment);
            count++;
            if (cost >= low) break;
        }
        _layoutCost = cost;
        int cut = Math.Max(0, ScreenLength - chars);
        ScreenOffset += cut;
        if (count >= change.Added.Length) return new(removed + cut, change.Added);
        var tail = change.Added[^count..];
        return new(removed + cut - change.Added[..^count].Sum(f => f.Text.Length), tail);
    }

    // Keep the same entry in view across a layout change, even when the header length changes.
    public (long Id, int Column) AnchorAt(int position)
    {
        foreach (var (entry, fragment) in _visible)
        {
            if (position < fragment.Text.Length) return (entry.Id, position < fragment.BodyStart ? -1 : position - fragment.BodyStart);
            position -= fragment.Text.Length;
        }
        return (long.MaxValue, 0);
    }

    public int PositionOf((long Id, int Column) anchor)
    {
        int position = 0;
        foreach (var (entry, fragment) in _visible)
        {
            if (entry.Id >= anchor.Id && fragment.Text.Length > 0)
                return anchor.Column < 0 ? position : position + Math.Min(fragment.Text.Length - 1, fragment.BodyStart + anchor.Column);
            position += fragment.Text.Length;
        }
        return Length;
    }

    // Bound the number of paragraphs RichEdit must lay out synchronously. Offsets and
    // search matches still refer to the full text. Never split a record or a match.
    public LogChange WindowAround(int position, int matchLength = 0)
    {
        const int budget = 8192;
        int before = ScreenLength;
        var rows = _visible.ToArray();
        int first = 0, start = 0;
        while (first < rows.Length && start + rows[first].Fragment.Text.Length <= position)
            start += rows[first++].Fragment.Text.Length;
        int end = start, last = first, cost = 0;
        while (last < rows.Length && (end < position + matchLength || cost < budget / 2))
        {
            var row = rows[last++].Fragment;
            end += row.Text.Length;
            cost += Cost(row);
        }
        while (first > 0 && cost < budget)
        {
            var row = rows[--first].Fragment;
            start -= row.Text.Length;
            cost += Cost(row);
        }
        while (last < rows.Length && cost < budget)
        {
            var row = rows[last++].Fragment;
            end += row.Text.Length;
            cost += Cost(row);
        }
        _layoutCost = cost;
        ScreenOffset = start;
        _hiddenAfter = Length - end;
        return new(before, rows[first..last].Select(row => row.Fragment).ToArray());
    }

    public LogChange ExpandScreen()
    {
        int before = ScreenLength;
        ScreenOffset = _hiddenAfter = 0;
        LogFragment[] all = _visible.Select(row => row.Fragment).ToArray();
        _layoutCost = all.Sum(Cost);
        return new(before, all);
    }

    public void Clear()
    {
        ScreenOffset = _hiddenAfter = _layoutCost = 0;
        _cursor = Log.Clear();
        Apply([], true);
    }
}
