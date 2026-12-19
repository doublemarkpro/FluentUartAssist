using System.Text;

namespace FluentUartAssist.Core;

// Track only traffic added after reset (or the version request), including split multibyte characters.
public sealed class FlashSerialMatch(long after, Encoding encoding, string expected)
{
    private long _cursor = after;
    private readonly Decoder _decoder = encoding.GetDecoder();
    private string _tail = "";

    public bool Check(TrafficLog log)
    {
        if (log.State.LastId <= _cursor) return false;
        var slice = log.Read(_cursor);
        if (slice.Entries.Length == 0 || slice.Entries[0].Id != _cursor + 1)
            throw new IOException("串口记录已清空或溢出，无法确认本次启动结果。");
        char[] buffer = new char[4096];
        foreach (var entry in slice.Entries)
        {
            _cursor = entry.Id;
            if (entry.Direction != Direction.RX) continue;
            ReadOnlySpan<byte> bytes = entry.Bytes;
            while (!bytes.IsEmpty)
            {
                _decoder.Convert(bytes, buffer, false, out int used, out int chars, out _);
                var text = _tail + new string(buffer, 0, chars);
                if (text.Contains(expected, StringComparison.Ordinal)) return true;
                _tail = text[Math.Max(0, text.Length - expected.Length + 1)..];
                bytes = bytes[used..];
            }
        }
        return false;
    }
}
