using System.Text.Json;

namespace FluentUartAssist.Core;

public sealed class MqttJsonDocument
{
    private readonly MqttJsonField _root;
    public string Formatted { get; }

    internal MqttJsonDocument(JsonElement root, string formatted)
    {
        Formatted = formatted;
        _root = new(root, "$", null);
        // Expand a small set of nested fields, but keep large arrays compact on first open.
        int remaining = 24 - _root.Count;
        if (remaining <= 0) return;
        foreach (var child in _root.Children)
        {
            if (child.Count == 0 || child.Count > remaining) continue;
            child.Expanded = true;
            remaining -= child.Count;
        }
    }

    public IEnumerable<MqttJsonField> Fields =>
        _root.Count == 0 ? [_root] : _root.Children.SelectMany(node => node.Visible());
}

public sealed class MqttJsonField
{
    private readonly JsonElement _value;
    private readonly MqttJsonField? _parent;
    private MqttJsonField[]? _children;
    public string Name { get; }
    public int Depth { get; }
    public int Count { get; }
    public bool Expanded { get; internal set; }
    public string Type => _value.ValueKind switch
    {
        JsonValueKind.Object => "对象",
        JsonValueKind.Array => "数组",
        JsonValueKind.String => "字符串",
        JsonValueKind.Number => "数字",
        JsonValueKind.Null => "空值",
        _ => "布尔"
    };

    public string Path => _parent == null ? "$" : _parent.Path +
        (_parent._value.ValueKind == JsonValueKind.Array ? Name :
            Name.Length > 0 && !char.IsDigit(Name[0]) && Name.All(c => c == '_' || char.IsLetterOrDigit(c))
                ? "." + Name : "[" + JsonSerializer.Serialize(Name) + "]");

    public string Value => _value.ValueKind == JsonValueKind.String ? _value.GetString()! : _value.GetRawText();
    public string Display => _value.ValueKind switch
    {
        JsonValueKind.Object => $"{{ {Count} 个字段 }}",
        JsonValueKind.Array => $"[ {Count} 项 ]",
        JsonValueKind.String when Value.Length == 0 => "\"\"",
        _ => TrafficFormatter.Escape(Value, true)
    };

    internal MqttJsonField(JsonElement value, string name, MqttJsonField? parent)
    {
        _value = value;
        Name = name;
        _parent = parent;
        Depth = parent?._parent == null ? 0 : parent.Depth + 1;
        Count = value.ValueKind switch
        {
            JsonValueKind.Array => value.GetArrayLength(),
            JsonValueKind.Object => value.EnumerateObject().Count(),
            _ => 0
        };
    }

    internal MqttJsonField[] Children => _children ??= _value.ValueKind switch
    {
        JsonValueKind.Array => _value.EnumerateArray().Select((item, index) => new MqttJsonField(item, $"[{index}]", this)).ToArray(),
        JsonValueKind.Object => _value.EnumerateObject().Select(p => new MqttJsonField(p.Value, p.Name, this)).ToArray(),
        _ => []
    };

    public void Toggle()
    {
        if (Count > 0) Expanded = !Expanded;
    }

    internal IEnumerable<MqttJsonField> Visible()
    {
        yield return this;
        if (!Expanded) yield break;
        foreach (var child in Children)
            foreach (var node in child.Visible()) yield return node;
    }
}
