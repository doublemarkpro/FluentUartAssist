using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record LyLinkReview(LyLinkMaintenanceSnapshot Before, LyLinkMaintenanceSnapshot? After)
{
    // Historical records are for comparison only. Never load firmware URLs or actions from a report.
    public static LyLinkReview Parse(string json)
    {
        if (json.Length > 512 * 1024) throw new InvalidDataException("记录文件过大。");
        try
        {
            var result = JsonSerializer.Deserialize<LyLinkReview>(json, new JsonSerializerOptions { MaxDepth = 10 });
            static bool Valid(string? s, int max = 160) => s != null && s.Length <= max && !s.Any(char.IsControl);
            static bool Check(LyLinkMaintenanceSnapshot? row) =>
                row != null && !string.IsNullOrWhiteSpace(row.Serial) && Valid(row.Serial) && Valid(row.Product) &&
                Valid(row.Firmware) && row.CapturedAt != default && row.Fields.Count is > 0 and <= 128 &&
                row.Fields.All(x => Valid(x.Key) && Valid(x.Value, 512));
            if (!Check(result?.Before) || result!.After != null && !Check(result.After))
                throw new InvalidDataException("维护记录缺少设备信息、时间或任务字段。");
            if (result.After != null) result.Before.Compare(result.After);
            return result;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { throw new InvalidDataException("无法读取维护记录，请选择此前导出的 JSON。", ex); }
    }

    public static string ForSharing(string text, IEnumerable<string> identifiers)
    {
        foreach (var id in identifiers.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().OrderByDescending(x => x.Length))
            text = text.Replace(id, "[设备]", StringComparison.OrdinalIgnoreCase);
        return Regex.Replace(text, @"(?i)(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}|\b[0-9a-f]{12,}\b", "[设备]");
    }
}
