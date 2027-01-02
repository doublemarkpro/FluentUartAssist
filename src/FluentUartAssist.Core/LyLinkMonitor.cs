using System.Diagnostics;
using System.Text;

namespace FluentUartAssist.Core;

/// <summary>The destination confirmed by the user, independently of a peer's editable alias.</summary>
public sealed record LyLinkRoute(LyLinkWirelessState State, LyLinkWirelessRole Role, string? Mac)
{
    public static LyLinkRoute? From(LyLinkWireless? status)
    {
        if (status == null) return null;
        var selected = status.Peers.FirstOrDefault(p => p.Index == status.ActiveIndex);
        return new(status.State, status.Role, selected is { Connected: true } ? selected.Mac : null);
    }

    public bool CanSend => State == LyLinkWirelessState.Connected
        ? Role == LyLinkWirelessRole.Host && Mac != null
        : Role is LyLinkWirelessRole.None or LyLinkWirelessRole.Host && Mac == null &&
          State is LyLinkWirelessState.Disabled or LyLinkWirelessState.Unpaired;
}

public sealed record LyLinkLogSnapshot(LogSlice Log, long Dropped, long InitialBytes = 0, long InitialLastId = 0)
{
    public string Format(WireFormat format, Charset charset, int maxBytes = int.MaxValue, string? channel = null)
    {
        var lines = channel == null ? Log.Entries : Log.Entries.Where(e => e.Channel == channel).ToArray();
        int start = lines.Length, bytes = 0;
        while (start > 0 && bytes + lines[start - 1].Bytes.Length <= maxBytes)
            bytes += lines[--start].Bytes.Length;
        var text = new StringBuilder();
        if (start > 0 || Log.State.Evicted > 0) text.AppendLine("… 仅显示最近的记录 …");
        if (start < lines.Length && lines[start].Id <= InitialLastId)
            text.AppendLine("── 启动时读取，可能包含调试器历史缓存 ──");
        var formatter = new TrafficFormatter(format, charset, escapeLines: false);
        for (int i = start; i < lines.Length; i++)
        {
            var row = lines[i];
            if (i > start && row.Id > InitialLastId && lines[i - 1].Id <= InitialLastId)
                text.AppendLine("── 后续接收 ──");
            if (i > start && row.Session != lines[i - 1].Session) text.AppendLine("── 采集间断或通道变化 ──");
            string value = formatter.Format(row);
            if (value.Length == 0) continue;
            text.Append($"{row.Time:HH:mm:ss.fff}  {row.Channel}  {row.Direction}  ").Append(value);
            if (!value.EndsWith('\n')) text.AppendLine();
        }
        return text.ToString();
    }
}

/// <summary>One reader per connection. All HID operations share the same serialized worker as the meter.</summary>
public sealed class LyLinkMonitor
{
    private readonly TrafficLog _log = new(4096, 512 * 1024);
    private LyLinkLogSnapshot? _frozen;
    private long _dropped;
    private bool _initial = true;
    private long _initialLastId;
    public long InitialBytes { get; private set; }
    public bool Paused => _frozen != null;
    public LyLinkTapFrame? Last { get; private set; }
    public LogState Counters => _log.State;
    public long Dropped => _dropped;
    public LyLinkLogSnapshot Snapshot() => _frozen ?? new(_log.Read(), _dropped, InitialBytes, _initialLastId);

    public void Pause(bool pause) => _frozen = pause ? Snapshot() : null;

    // Never move the probe cursor or discard bytes consumed by another application.
    public void Clear()
    {
        _log.Clear(true);
        _dropped = 0;
        _initial = false;
        InitialBytes = _initialLastId = 0;
        _frozen = null;
    }

    public void Accept(LyLinkTapFrame frame)
    {
        if (frame.Dropped > 0 || Last != null && (frame.Rtt != Last.Rtt || frame.BaudRate != Last.BaudRate))
            _log.BeginSession();
        Last = frame;
        _dropped += frame.Dropped;
        _log.Append(Direction.RX, frame.Data, frame.Rtt ? "RTT" : "UART");
        // The probe can replay its ring on a fresh T2 subscription. The first short block
        // marks the approximate live edge, not a timestamp for when the target sent the data.
        if (_initial)
        {
            InitialBytes += frame.Data.Length;
            _initialLastId = _log.State.LastId;
            if (frame.Data.Length < 480) _initial = false;
        }
    }

    public void Sent(int count, byte[] bytes, bool rtt)
    {
        _log.Append(Direction.TX, bytes.AsSpan(0, count), rtt ? "RTT" : "UART");
    }

    // Drain backlogs in short bursts. Even on a continuously busy UART the meter gets its turn.
    public static LyLinkTapFrame[] ReadBurst(LyLinkClient client, uint? cursor)
    {
        long start = Stopwatch.GetTimestamp();
        var result = new List<LyLinkTapFrame>();
        do
        {
            var frame = client.ReadTap(cursor);
            result.Add(frame);
            cursor = frame.Cursor;
            if (frame.Data.Length < 480) break;
        } while (result.Count < 10 && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 75);
        return [.. result];
    }

    public static int SendChecked(LyLinkClient client, LyLinkRoute expected, LyLinkTapFrame mode,
        uint? cursor, byte[] packet, out LyLinkTapFrame? pending)
    {
        pending = null;
        if (packet.Length is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(packet));
        if (!expected.CanSend || expected != LyLinkRoute.From(client.ReadWireless()))
            throw new InvalidOperationException("无线目标已变化或不可用，未发送数据。");
        pending = client.ReadTap(cursor);
        if (mode.Rtt != pending.Rtt || mode.BaudRate != pending.BaudRate || pending.Syncing || pending.LineError)
            throw new InvalidOperationException("当前通道、波特率或线路状态发生变化，未发送数据。");
        return client.SendTap(packet);
    }
}
