namespace FluentUartAssist.Core;

public static class NetworkPreview
{
    public static string Render(IEnumerable<NetworkEvent> history, bool stream, WireFormat format, Charset charset)
    {
        // Each TCP peer owns an independent decoder. UDP datagrams and MQTT messages are self-contained.
        var decoders = new Dictionary<string, TrafficFormatter>();
        var lines = new Queue<string>();
        int size = 0;
        foreach (var e in history)
        {
            string body = e.Status;
            if (e.Direction is { } direction)
            {
                if (!decoders.TryGetValue(e.Endpoint, out var formatter))
                    formatter = new TrafficFormatter(format, charset, false);
                if (stream) decoders[e.Endpoint] = formatter;
                var data = e.Bytes.Length > 8192 ? e.Bytes[..8192] : e.Bytes;
                body = formatter.Format(new(0, e.Time, direction, data, 0));
                if (data.Length != e.Bytes.Length)
                {
                    body += $" …（共 {e.Bytes.Length} B）";
                    if (direction == Direction.RX) decoders.Remove(e.Endpoint);
                }
            }
            else decoders.Remove(e.Endpoint);
            string line = $"{e.Time:HH:mm:ss.fff}   {e.Direction}   {e.Endpoint}    {body}";
            lines.Enqueue(line);
            size += line.Length;
            while (lines.Count > 1 && size > 32768) size -= lines.Dequeue().Length;
        }
        return string.Join("\r\n", lines);
    }
}
