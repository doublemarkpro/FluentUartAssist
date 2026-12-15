using System.Collections.ObjectModel;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;

namespace FluentUartAssist;

public sealed class LogRow(TrafficEntry entry, string body, bool time)
{
    public string Time { get; } = entry.Time.ToString("HH:mm:ss.fff");
    public Visibility ShowTime { get; } = time ? Visibility.Visible : Visibility.Collapsed;
    public Visibility Rx { get; } = entry.Direction == Direction.RX ? Visibility.Visible : Visibility.Collapsed;
    public Visibility Tx { get; } = entry.Direction == Direction.TX ? Visibility.Visible : Visibility.Collapsed;
    public string Body { get; } = body;
    public string ShortText => Body.Length <= 512 ? Body : Body[..(char.IsHighSurrogate(Body[511]) ? 511 : 512)] + "…";

    public override string ToString() => $"{(time ? Time + "  " : "")}{entry.Direction}  {Body}";
}

internal sealed class TerminalViewModel
{
    private const int ViewSize = 1500;
    private readonly Queue<TrafficEntry> _visible = new();
    private TrafficFormatter _formatter = new(WireFormat.Text);
    private long _cursor;
    private bool _time = true;

    public TrafficLog Log { get; } = new();
    public ObservableCollection<LogRow> Rows { get; } = [];
    public WireFormat Format { get; private set; }
    public Charset Encoding { get; private set; }
    public bool Paused { get; set; }

    public string Describe(LogState state)
    {
        string prefix = Paused ? $"已暂停 · 新增 {state.LastId - _cursor:N0} 条   " : "";
        string count = state.Count > ViewSize ? $"显示最近 {ViewSize:N0} 条 · 缓冲 {state.Count:N0} 条" : $"{state.Count:N0} 条记录";
        return prefix + count + (state.Evicted == 0 ? "" : $" · 已覆盖 {state.Evicted:N0} 条");
    }

    public void Reformat(WireFormat format, bool time, Charset encoding)
    {
        Format = format;
        _time = time;
        Encoding = encoding;
        _formatter = new(format, encoding);
        Rows.Clear();
        foreach (var entry in _visible) Rows.Add(new(entry, _formatter.Format(entry), time));
    }

    public bool Refresh()
    {
        if (Paused || _cursor == Log.State.LastId) return false;
        var batch = Log.Read(_cursor, ViewSize);
        if (batch.Entries.Length == 0) return false;
        if (batch.Entries[0].Id > _cursor + 1 || batch.Entries.Length == ViewSize)
        {
            _visible.Clear();
            Rows.Clear();
            _formatter = new(Format, Encoding);
        }
        foreach (var entry in batch.Entries)
        {
            if (_visible.Count == ViewSize)
            {
                _visible.Dequeue();
                Rows.RemoveAt(0);
            }
            _visible.Enqueue(entry);
            Rows.Add(new(entry, _formatter.Format(entry), _time));
        }
        _cursor = batch.State.LastId;
        return true;
    }

    public void Clear()
    {
        _cursor = Log.Clear();
        _visible.Clear();
        Rows.Clear();
        _formatter = new(Format, Encoding);
    }
}
