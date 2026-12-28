using System.Text.Encodings.Web;
using System.Text.Json;

namespace FluentUartAssist.Core;

// MQTT publishes are discrete messages. Never carry a partial character into the next payload.
public sealed class MqttMessage
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public NetworkEvent Entry { get; }
    public bool IsReceive => Entry.Direction == Direction.RX;
    public bool IsSend => Entry.Direction == Direction.TX;
    public bool IsNotice => Entry.Direction == null;
    public string Time => Entry.Time.ToString("HH:mm:ss.fff");
    public string Topic => TrafficFormatter.Escape(Entry.Endpoint, true);
    public string Size => Entry.Direction == null ? "" : $"{Entry.Bytes.Length:N0} B";
    public string Body { get; }
    public string BodyPreview { get; }
    public string LogLine => $"{Time}   {Entry.Direction}   {Topic}    {Body}";

    public MqttMessage(NetworkEvent entry, WireFormat format, Charset charset)
    {
        Entry = entry;
        Body = entry.Direction == null ? entry.Status : format == WireFormat.Hex
            ? Packet.FormatHex(entry.Bytes)
            : TrafficFormatter.Escape(charset.EncodingFor().GetString(entry.Bytes), false);

        // Keep the list compact without truncating searchable, copyable or parseable data.
        var span = Body.AsSpan().Trim();
        int length = Math.Min(span.Length, 256);
        if (length > 0 && char.IsHighSurrogate(span[length - 1])) length--;
        BodyPreview = Body.Length == 0 ? "（空消息）" : span.IsEmpty ? TrafficFormatter.Escape(Body[..Math.Min(32, Body.Length)], true)
            : span[..length].ToString().Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ')
                + (span.Length > length ? "…" : "");
    }

    public bool Matches(Direction? direction, string search) =>
        (direction == null || Entry.Direction == direction) &&
        (Entry.Endpoint.Contains(search, StringComparison.OrdinalIgnoreCase) ||
         Body.Contains(search, StringComparison.OrdinalIgnoreCase));

    public string? PrettyJson() => ParseJson()?.Formatted;

    public MqttJsonDocument? ParseJson()
    {
        // Bound indentation costs on untrusted messages. Always retain the original text and bytes.
        if (Entry.Direction == null || Body.Length > 128 * 1024) return null;
        var input = Body.AsMemory();
        if (input.Span is ['\uFEFF', ..]) input = input[1..];
        if (input.Span.TrimStart() is not ['{' or '[', ..]) return null;
        try
        {
            using var doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 });
            string formatted = JsonSerializer.Serialize(doc.RootElement, Indented);
            return new(doc.RootElement.Clone(), formatted);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}
