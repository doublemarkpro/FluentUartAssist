namespace FluentUartAssist.Core;

public enum LyLinkWatchScope { All, Global, Static, Structure, Array, Manual }

/// <summary>Groups are for navigation only. Only scalar entries can be added to the reader.</summary>
public sealed record LyLinkWatchEntry(LyLinkSymbol? Symbol, LyLinkContainer? Group, int Count)
{
    public override string ToString() => Group is { } parent
        ? $"▸  0x{parent.Address:X8}    {parent.Name}    ·    {(parent.IsArray ? "数组" : "结构体")}  ({Count})"
        : $"    0x{Symbol!.Address:X8}    {Symbol.Name}    ·    {Symbol.Type?.ToString() ?? $"{Symbol.Size} B"}";
}

public static class LyLinkWatchCatalog
{
    public static LyLinkWatchEntry[] Browse(IEnumerable<LyLinkSymbol> symbols, IReadOnlySet<uint> selected,
        LyLinkWatchScope scope, string search, LyLinkContainer? parent = null)
    {
        var result = new List<LyLinkWatchEntry>();
        string term = search.Trim();
        var groups = new Dictionary<LyLinkContainer, int>();
        foreach (var s in symbols)
        {
            if (selected.Contains(s.Address) || parent != null && parent != s.Container) continue;
            bool include = scope switch
            {
                LyLinkWatchScope.Global => !s.IsStatic,
                LyLinkWatchScope.Static => s.IsStatic,
                LyLinkWatchScope.Structure => s.Container is { IsArray: false },
                LyLinkWatchScope.Array => s.Container is { IsArray: true },
                LyLinkWatchScope.Manual => s.Type == null,
                _ => true
            };
            if (!include) continue;
            if (term.Length != 0)
            {
                // Search through collapsed groups, including array subscripts.
                const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
                if (!(s.Name.Contains(term, comparison) || s.Section.Contains(term, comparison) ||
                    (s.Type?.ToString().Contains(term, comparison) ?? false) ||
                    $"0x{s.Address:X8}".Contains(term, comparison))) continue;
            }
            else if (parent == null && s.Container is { } group)
            {
                if (groups.TryGetValue(group, out int i))
                    result[i] = result[i] with { Count = result[i].Count + 1 };
                else
                {
                    groups.Add(group, result.Count);
                    result.Add(new(null, group, 1));
                }
                continue;
            }
            result.Add(new(s, null, 1));
        }
        return [.. result];
    }
}
