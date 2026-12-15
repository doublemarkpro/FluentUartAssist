namespace FluentUartAssist.Core;

/// <summary>Ordering and check marks belong to one tool in one window. Commands are immutable shared library entries.</summary>
public sealed class CommandPlan(bool replies)
{
    private readonly List<CommandSpec> _items = [];
    private readonly HashSet<CommandSpec> _enabled = new(ReferenceEqualityComparer.Instance);
    public string? Group { get; set; }
    public IEnumerable<string> Groups => _items.Select(c => c.Group).Distinct();
    public IEnumerable<CommandSpec> Visible => _items.Where(c => Group == null || c.Group == Group);
    public bool IsEnabled(CommandSpec item) => _enabled.Contains(item);
    public CommandSpec[] Snapshot() => [.. Visible.Where(IsEnabled)];

    public void SetEnabled(CommandSpec item, bool enabled)
    {
        if (enabled) _enabled.Add(item);
        else _enabled.Remove(item);
    }

    public void Synchronize(IReadOnlyList<CommandSpec> previous, IReadOnlyList<CommandSpec> library)
    {
        bool Include(CommandSpec c) => !replies || c.Trigger.Length > 0;
        var incoming = new HashSet<CommandSpec>(library.Where(Include), ReferenceEqualityComparer.Instance);
        // Editing replaces an entry in place. Keep its position, require review before sending changed content.
        if (previous.Count == library.Count)
            for (int i = 0; i < previous.Count; i++)
            {
                // Library-only sorting must not reorder a task or turn duplicates into the same entry.
                if (ReferenceEquals(previous[i], library[i]) || incoming.Contains(previous[i])) continue;
                int position = _items.FindIndex(c => ReferenceEquals(c, previous[i]));
                if (position >= 0 && Include(library[i])) _items[position] = library[i];
            }
        _enabled.IntersectWith(incoming);
        _items.RemoveAll(item => !incoming.Contains(item));
        incoming.ExceptWith(_items);
        _items.AddRange(library.Where(incoming.Contains));
        if (Group != null && !Groups.Contains(Group)) Group = null;
    }

    public void Move(CommandSpec item, int delta)
    {
        var visible = Visible.ToList();
        int i = visible.FindIndex(c => ReferenceEquals(c, item));
        if (delta is not (-1 or 1) || i < 0 || i + delta < 0 || i + delta >= visible.Count) return;
        int a = _items.FindIndex(c => ReferenceEquals(c, item));
        int b = _items.FindIndex(c => ReferenceEquals(c, visible[i + delta]));
        (_items[a], _items[b]) = (_items[b], _items[a]);
    }
}
