namespace FluentUartAssist.Drawings;

// Keys are local to a document. A duplicated name or terminal has no unique
// owner and must never silently resolve to whichever object was read last.
internal sealed class DrawingNetMap
{
    private readonly Dictionary<string, DrawingNet?> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Part, string Pin), DrawingNet?> _owners = [];
    private readonly Dictionary<DrawingNet, HashSet<(string Part, string Pin)>> _pins = [];

    public void Add(DrawingNet net)
    {
        var name = net.Name.Trim();
        if (!_names.TryAdd(name, net)) _names[name] = null;
        _pins.Add(net, []);
    }

    public void AddPin(DrawingNet net, string? designator, string? number)
    {
        if (string.IsNullOrWhiteSpace(designator) || string.IsNullOrWhiteSpace(number)) return;
        var key = (designator.Trim().ToUpperInvariant(), number.Trim().ToUpperInvariant());
        if (key.Item1.Contains('?') || !_pins[net].Add(key)) return;
        if (!_owners.TryAdd(key, net)) _owners[key] = null;
    }

    public DrawingNet? Match(DrawingNet source, DrawingNetMap other)
    {
        // A split, merge or conflicting label must not select a different net
        // when the user follows the signal back in the other direction.
        var candidate = Resolve(source, other);
        return candidate != null && other.Resolve(candidate, this) == source ? candidate : null;
    }

    private DrawingNet? Resolve(DrawingNet source, DrawingNetMap other)
    {
        if (!_pins.TryGetValue(source, out var pins)) return null;
        var name = source.Name.Trim();
        var named = name.Length > 0 ? other._names.GetValueOrDefault(name) : null;
        DrawingNet? wired = null;
        foreach (var pin in pins)
        {
            if (_owners[pin] == null || !other._owners.TryGetValue(pin, out var owner) || owner == null) continue;
            if (wired != null && wired != owner) return null;
            wired = owner;
        }
        // Automatic names sometimes use different pins on the same net.
        if (named != null && wired != null && named != wired) return null;
        return wired ?? named;
    }
}

// One instance per tab. Only open tabs in this viewer can share a selection.
// The target always renders its own primitives, never the source's geometry.
public sealed class DrawingLink
{
    private sealed class Group
    {
        public readonly List<DrawingLink> Members = [];
        public bool Enabled = true;
        public DrawingLink? Source;
    }

    private readonly Group _group;
    private readonly AltiumDrawing _drawing;
    public DrawingNet? Net { get; private set; }
    public bool Available => _group.Members.Any(m => m._drawing.IsBoard != _drawing.IsBoard);
    public bool Enabled => _group.Enabled && Available;
    public string? Unmatched => Enabled && Net == null ? _group.Source?.Net?.Name : null;
    public IEnumerable<string> Peers => _group.Members.Where(m => m._drawing.IsBoard != _drawing.IsBoard)
        .Select(m => m._drawing.Name);

    public DrawingLink(AltiumDrawing drawing, IEnumerable<DrawingLink> open)
    {
        _drawing = drawing;
        var peer = drawing.ProjectKey == null || drawing.IsPanel ? null : open.FirstOrDefault(m =>
            !m._drawing.IsPanel && StringComparer.OrdinalIgnoreCase.Equals(m._drawing.ProjectKey, drawing.ProjectKey));
        _group = peer?._group ?? new Group();
        _group.Members.Add(this);
        if (Enabled && _group.Source is { } source) source.Synchronize();
    }

    public void Close()
    {
        _group.Members.Remove(this);
        if (_group.Source == this)
            _group.Source = _group.Members.FirstOrDefault(m => m.Net != null);
    }

    public void SetEnabled(bool enabled)
    {
        _group.Enabled = enabled;
        if (enabled) Select(Net);
    }

    public void Select(DrawingNet? net)
    {
        Net = net;
        _group.Source = this;
        if (Enabled) Synchronize();
    }

    private void Synchronize()
    {
        foreach (var peer in _group.Members)
        {
            if (peer == this) continue;
            peer.Net = Net != null && peer._drawing.IsBoard != _drawing.IsBoard
                ? _drawing.NetMap.Match(Net, peer._drawing.NetMap) : null;
        }

        // Multiple schematic sheets may use the same local label. Propagate
        // between them only through an actual match on their physical board.
        if (Net == null) return;
        foreach (var sibling in _group.Members)
        {
            if (sibling == this || sibling._drawing.IsBoard != _drawing.IsBoard) continue;
            foreach (var bridge in _group.Members)
            {
                if (bridge._drawing.IsBoard == _drawing.IsBoard || bridge.Net == null) continue;
                var match = bridge._drawing.NetMap.Match(bridge.Net, sibling._drawing.NetMap);
                if (match == null) continue;
                if (sibling.Net != null && sibling.Net != match) { sibling.Net = null; break; }
                sibling.Net = match;
            }
        }
    }
}
