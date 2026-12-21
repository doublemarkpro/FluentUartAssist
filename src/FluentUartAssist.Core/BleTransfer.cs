using System.Text;

namespace FluentUartAssist.Core;

// Always query the negotiated MTU again between writes. A Write Request/Command uses three ATT header bytes.
public sealed class BleWriter(Func<int> mtu, int gapMs, Func<byte[], CancellationToken, Task> write) : IPacketSender
{
    public static int PayloadLimit(int mtu) => Math.Min(512, (mtu >= 23 ? mtu : 23) - 3);

    public async Task SendAsync(byte[] data, CancellationToken token = default)
    {
        if (data.Length is 0 or > Packet.MaxLength || gapMs is < 0 or > 60000)
            throw new ArgumentException("发送长度或分包间隔无效。");
        int offset = 0;
        while (offset < data.Length)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(PayloadLimit(mtu()), data.Length - offset);
            await write(data.AsSpan(offset, length).ToArray(), token).ConfigureAwait(false);
            offset += length;
            if (offset < data.Length && gapMs != 0) await Task.Delay(gapMs, token).ConfigureAwait(false);
        }
    }
}

// A UTF-8 or GB2312 character can span multiple notifications. Each direction and source owns a decoder.
public sealed class BleLogFormatter(WireFormat format, Charset receive)
{
    private readonly Dictionary<(string?, Direction, Charset), TrafficFormatter> _streams = [];

    public string Format(TrafficEntry entry)
    {
        if (format == WireFormat.Hex) return Packet.FormatHex(entry.Bytes);
        Charset encoding = entry.SentAs ?? receive;
        var key = (entry.Channel, entry.Direction, encoding);
        if (!_streams.TryGetValue(key, out var stream))
            _streams[key] = stream = new TrafficFormatter(WireFormat.Text, encoding);
        return stream.Format(entry.Direction == Direction.RX ? entry : entry with { Direction = Direction.RX });
    }

    public static async Task ExportAsync(Stream output, TrafficEntry[] entries, Charset receive)
    {
        var formatter = new BleLogFormatter(WireFormat.Text, receive);
        await using var writer = new StreamWriter(output, new UTF8Encoding(true), 65536, leaveOpen: true);
        await writer.WriteLineAsync("时间\t连接序号\t方向\t服务/特征@句柄\t字节数\t文本\tHEX").ConfigureAwait(false);
        foreach (var r in entries)
            await writer.WriteLineAsync($"{r.Time:yyyy-MM-dd HH:mm:ss.fff}\t{r.Session}\t{r.Direction}\t{r.Channel}\t{r.Bytes.Length}\t{formatter.Format(r)}\t{Packet.FormatHex(r.Bytes)}").ConfigureAwait(false);
    }
}
