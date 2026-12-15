namespace FluentUartAssist.Core;

/// <summary>Owned by the UI dispatcher. Reserve a physical port before starting its asynchronous open.</summary>
public sealed class SessionGroup<T> where T : class
{
    private readonly SortedDictionary<int, T> _members = [];
    private readonly Dictionary<T, string> _ports = new(ReferenceEqualityComparer.Instance);
    public IEnumerable<T> Members => _members.Values;
    public int Count => _members.Count;

    public int Add(T member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (SlotOf(member) != 0) throw new InvalidOperationException("会话已存在");
        int slot = 1;
        while (_members.ContainsKey(slot)) slot++;
        _members.Add(slot, member);
        return slot;
    }

    public static string SettingsFile(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slot);
        return slot == 1 ? "settings.json" : Path.Combine("sessions", $"{slot}.json");
    }

    private int SlotOf(T member) => _members.FirstOrDefault(p => ReferenceEquals(p.Value, member)).Key;

    public T? Owner(string? port) => port is null or PortOptions.Local
        ? null : _ports.FirstOrDefault(p => p.Value.Equals(port, StringComparison.OrdinalIgnoreCase)).Key;

    public bool TryReserve(T member, string port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(port);
        return SlotOf(member) != 0 && Owner(port) == null && _ports.TryAdd(member, port);
    }

    public void Release(T member) => _ports.Remove(member);

    public void Remove(T member)
    {
        Release(member);
        _members.Remove(SlotOf(member));
    }
}
