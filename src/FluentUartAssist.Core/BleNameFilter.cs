namespace FluentUartAssist.Core;

// Filter on the advertised name only. MAC addresses and display placeholders are not names.
public readonly record struct BleNameFilter(string Query, bool HideUnnamed = true)
{
    public bool Matches(string? name)
    {
        string query = Query?.Trim() ?? "";
        return string.IsNullOrWhiteSpace(name)
            ? !HideUnnamed && query.Length == 0
            : name.Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}
