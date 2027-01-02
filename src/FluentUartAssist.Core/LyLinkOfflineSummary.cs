namespace FluentUartAssist.Core;

public sealed record LyLinkBatchSummary(string Total, string Passed, string Failed, string Left)
{
    public static LyLinkBatchSummary From(IReadOnlyDictionary<string, string> fields)
    {
        string Get(params string[] keys)
        {
            var found = fields.Where(f => keys.Contains(f.Key.ToLowerInvariant().Replace("_", ""))).Select(f => f.Value.Trim()).Distinct().ToArray();
            return found.Length == 1 && uint.TryParse(found[0], out uint value) ? value.ToString("N0") : "未报告";
        }
        return new(Get("total", "totalcount", "runs", "已烧录"), Get("success", "successcount", "passed", "成功"),
            Get("failed", "fail", "failcount", "失败"), Get("remaining", "runsleft", "remainingruns", "剩余次数"));
    }

    public static string Cell(string? value)
    {
        value ??= "未报告";
        if (value.TrimStart().FirstOrDefault() is '=' or '-' or '+' or '@') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
