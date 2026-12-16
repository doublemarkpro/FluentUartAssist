namespace FluentUartAssist.Core;

public static class CommandLibrary
{
    public const int Limit = 500;
    public const string FullMessage = "指令库已达 500 条上限，请先导出备份并移除不需要的指令。";

    // A pure append leaves the grip indices and existing selection handlers valid.
    public static int AppendStart(IReadOnlyList<CommandSpec> previous, IReadOnlyList<CommandSpec> next)
    {
        if (next.Count <= previous.Count) return 0;
        for (int i = 0; i < previous.Count; i++)
            if (!ReferenceEquals(previous[i], next[i])) return 0;
        return previous.Count;
    }

    // Reorder only the slots in the displayed group. Entries in other groups stay in place.
    public static List<CommandSpec> Reorder(IReadOnlyList<CommandSpec> source, string? group, int from, int to)
    {
        int[] slots = Enumerable.Range(0, source.Count)
            .Where(i => group == null || source[i].Group == group).ToArray();
        if ((uint)from >= slots.Length || (uint)to >= slots.Length)
            throw new ArgumentOutOfRangeException(nameof(to), "指令位置已变化。");
        var copy = source.ToList();
        int step = Math.Sign(to - from);
        for (int i = from; i != to; i += step) copy[slots[i]] = source[slots[i + step]];
        copy[slots[to]] = source[slots[from]];
        return copy;
    }

    // A command can have an identical duplicate. Operations must address the selected instances only.
    public static List<CommandSpec> Change(IReadOnlyList<CommandSpec> source,
        IEnumerable<CommandSpec> selected, string? destination)
    {
        var set = new HashSet<CommandSpec>(selected, ReferenceEqualityComparer.Instance);
        if (set.Count == 0 || source.Count(set.Contains) != set.Count)
            throw new InvalidOperationException("所选指令已变化，请重新选择。");
        destination = destination?.Trim();
        if (destination != null && (destination.Length is 0 or > 48 || destination == "全部分组" ||
            destination.Any(char.IsControl))) throw new ArgumentException("请输入有效分组名，最多 48 个字符。");
        var result = new List<CommandSpec>(source.Count);
        foreach (var item in source)
        {
            if (!set.Contains(item) || item.Group == destination) result.Add(item);
            else if (destination != null) result.Add(item with { Group = destination });
        }
        return result;
    }
}
