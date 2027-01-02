using System.Collections.ObjectModel;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkMaintenanceChange(string Key, string? Before, string? After);

/// <summary>Device-reported text, not inferred counts. An absent field differs from an empty value.</summary>
public sealed class LyLinkMaintenanceSnapshot(string serial, string product, string firmware, DateTimeOffset capturedAt,
    IReadOnlyDictionary<string, string> fields)
{
    public string Serial { get; } = serial;
    public string Product { get; } = product;
    public string Firmware { get; } = firmware;
    public DateTimeOffset CapturedAt { get; } = capturedAt;
    public IReadOnlyDictionary<string, string> Fields { get; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(fields, StringComparer.Ordinal));

    public IReadOnlyList<LyLinkMaintenanceChange> Compare(LyLinkMaintenanceSnapshot after)
    {
        if (string.IsNullOrWhiteSpace(Serial) || !string.Equals(Serial, after.Serial, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("前后调试器序列号不一致，不能比较任务。");
        if (Fields.Count == 0 || after.Fields.Count == 0)
            throw new InvalidOperationException("缺少任务快照，无法核对计数。");
        var changes = new List<LyLinkMaintenanceChange>();
        foreach (var key in Fields.Keys.Union(after.Fields.Keys, StringComparer.Ordinal))
        {
            Fields.TryGetValue(key, out string? before);
            after.Fields.TryGetValue(key, out string? current);
            if (current != before) changes.Add(new(key, before, current));
        }
        return changes.AsReadOnly();
    }
}

public sealed partial class LyLinkClient
{
    // The length byte counts UTF-8 bytes, excluding the three-byte reply header.
    private string OfflineText(byte command)
    {
        var packet = Read([0x80, command], 3);
        int length = packet[2];
        if (length == 0 || length > packet.Length - 3) throw new InvalidDataException("离线任务回复为空或不完整。");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(packet, 3, length).TrimEnd('\0'); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("离线任务回复不是完整的 UTF-8 文本。", ex); }
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("离线任务回复含无效控制字符。");
        return text;
    }

    /// <summary>0x60 is an inventory of key/value lines. No fixed counter schema is assumed.</summary>
    public IReadOnlyDictionary<string, string> ReadOfflineStatus()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(OfflineText(0x60));
        while (reader.ReadLine() is { } line)
        {
            int separator = line.IndexOf(':');
            if (separator < 0) continue; // The reference tool skips banner lines.
            string key = line[..separator].Trim();
            if (key.Length == 0 || !fields.TryAdd(key, line[(separator + 1)..].Trim()))
                throw new InvalidDataException("离线任务字段名为空或重复。");
        }
        if (fields.Count == 0) throw new InvalidDataException("调试器未返回可辨认的离线任务字段。");
        return new ReadOnlyDictionary<string, string>(fields);
    }

    internal void CheckOfflineSerial(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial.Length > 128 || serial.Any(c => c < 33 || c > 126 || c is '\\' or '/'))
            throw new InvalidOperationException("调试器序列号无效，无法核对设备。");
        if (!serial.Equals(Info(3), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("调试器序列号已变化，请重新连接。");
    }

    public LyLinkMaintenanceSnapshot ReadMaintenance(string serial)
    {
        CheckOfflineSerial(serial);
        string product = Product, firmware = Firmware;
        var fields = ReadOfflineStatus();
        return new(serial, product, firmware, DateTimeOffset.Now, fields);
    }
}
