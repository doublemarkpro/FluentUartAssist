using System.Text;

namespace FluentUartAssist.Core;

public enum Direction { RX, TX }
public sealed record TrafficEntry(long Id, DateTime Time, Direction Direction, byte[] Bytes, int Session)
{
    public string? Channel { get; init; }
    public Charset? SentAs { get; init; }
}
public readonly record struct LogState(long Rx, long Tx, long LastId, int Count, long Evicted);
public sealed record LogSlice(LogState State, TrafficEntry[] Entries);

/// <summary>Keep original byte blocks. The UI, pause state and exports use independent cursors.</summary>
public sealed class TrafficLog(int capacity = 200_000, int byteLimit = 32 * 1024 * 1024)
{
    private readonly TrafficEntry?[] _ring = new TrafficEntry[capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity))];
    private readonly Lock _gate = new();
    private long _rx, _tx, _evicted, _lastId;
    private int _count, _bytes, _session;

    // Subscribers enqueue only. No file I/O, parsing or UI work on the serial thread.
    internal event Action<TrafficEntry>? Appended;

    // A display wake-up does not need to hold the capture lock.
    public event Action? DataAvailable;

    public void BeginSession() { lock (_gate) _session++; }
    public void ResetCounters() { lock (_gate) _rx = _tx = 0; }
    public long Clear(bool resetCounters = false)
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _count = _bytes = 0;
            if (resetCounters) _rx = _tx = 0;
            _evicted = 0;
            return _lastId;
        }
    }

    public LogState State { get { lock (_gate) return new(_rx, _tx, _lastId, _count, _evicted); } }

    public void Append(Direction direction, ReadOnlySpan<byte> bytes, string? channel = null, Charset? sentAs = null)
    {
        if (bytes.IsEmpty) return;
        var data = bytes.ToArray();
        lock (_gate)
        {
            if (direction == Direction.RX) _rx += data.Length;
            else _tx += data.Length;
            while (_count > 0 && (_count == _ring.Length || _bytes + data.Length > byteLimit))
            {
                int first = (int)((_lastId - _count) % _ring.Length);
                _bytes -= _ring[first]!.Bytes.Length;
                _ring[first] = null;
                _count--;
                _evicted++;
            }
            int slot = (int)(_lastId % _ring.Length);
            _ring[slot] = new(++_lastId, DateTime.Now, direction, data, _session) { Channel = channel, SentAs = sentAs };
            _count++;
            _bytes += data.Length;
            Appended?.Invoke(_ring[slot]!);
        }
        DataAvailable?.Invoke();
    }

    public LogSlice Read(long after = 0, int limit = int.MaxValue)
    {
        lock (_gate)
        {
            int n = (int)Math.Clamp(_lastId - after, 0L, Math.Min(_count, limit));
            var entries = new TrafficEntry[n];
            for (int i = 0; i < n; i++)
                entries[i] = _ring[(int)((_lastId - n + i) % _ring.Length)]!;
            return new(State, entries);
        }
    }

    public static async Task ExportAsync(Stream output, IEnumerable<TrafficEntry> entries, WireFormat format, bool rawRx, Charset charset = Charset.Utf8)
    {
        if (rawRx)
        {
            foreach (var row in entries)
                if (row.Direction == Direction.RX)
                    await output.WriteAsync(row.Bytes).ConfigureAwait(false);
            return;
        }

        var formatter = new TrafficFormatter(format, charset);
        await using var text = new StreamWriter(output, new UTF8Encoding(false), 65536, leaveOpen: true);
        foreach (var row in entries)
            await text.WriteLineAsync($"{row.Time:yyyy-MM-dd HH:mm:ss.fff}\t{row.Direction}\t{formatter.Format(row)}").ConfigureAwait(false);
    }
}

public sealed class TrafficFormatter(WireFormat format, Charset charset = Charset.Utf8, bool escapeLines = true)
{
    // Multibyte characters can span reads. TX must never complete an RX sequence.
    private readonly Decoder _decoder = charset.EncodingFor().GetDecoder();
    private int _session = -1;

    public string Format(TrafficEntry row)
    {
        if (format == WireFormat.Hex) return Packet.FormatHex(row.Bytes);
        if (_session != row.Session)
        {
            _decoder.Reset();
            _session = row.Session;
        }
        string value;
        if (row.Direction == Direction.TX) value = charset.EncodingFor().GetString(row.Bytes);
        else
        {
            var buffer = new char[charset.EncodingFor().GetMaxCharCount(row.Bytes.Length)];
            int n = _decoder.GetChars(row.Bytes, buffer, false);
            value = new string(buffer, 0, n);
        }

        return Escape(value, escapeLines);
    }

    internal static string Escape(string value, bool escapeLines)
    {
        // The record-oriented export keeps delimiters escaped. The terminal can render them instead.
        if (!value.Any(char.IsControl)) return value;
        var result = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (!escapeLines && c is '\r' or '\n' or '\t') result.Append(c);
            else if (c == '\r') result.Append(@"\r");
            else if (c == '\n') result.Append(@"\n");
            else if (c == '\t') result.Append(@"\t");
            else if (char.IsControl(c)) result.Append($"\\x{(int)c:X2}");
            else result.Append(c);
        }
        return result.ToString();
    }
}
