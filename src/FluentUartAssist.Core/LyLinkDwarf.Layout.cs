namespace FluentUartAssist.Core;

internal static partial class LyLinkDwarf
{
    // Type DAGs and nested arrays can expand much faster than the .debug_info section.
    // Bound both work and output across the file, including rejected or duplicate descriptions.
    private sealed class Limits
    {
        public int Steps = 1_000_000;
        public int Leaves = 65536;
        public int FieldCharacters = 8 * 1024 * 1024;
        public int Characters = 8 * 1024 * 1024;
    }

    private const int MaxMembers = 4096;

    private static LyLinkSymbol[]? ResolveObject(LyLinkSymbol root, Dictionary<uint, Node> types,
        uint reference, Limits limits)
    {
        Node? Resolve(uint id)
        {
            for (int depth = 0; depth < 24 && --limits.Steps >= 0; depth++)
            {
                if (!types.TryGetValue(id, out var type) || type.Unsupported) return null;
                if (type.Tag is BaseTag or ArrayTag or StructureTag) return type;
                id = type.Target;
            }
            return null;
        }

        // No inferred sizes from names or from the next member's address. Only ordinary,
        // fixed-stride C arrays with zero-based, constant bounds can be expanded.
        uint Width(Node? node, int depth)
        {
            if (node == null || depth > 24 || --limits.Steps < 0) return 0;
            if (node.Tag != ArrayTag) return node.Size;
            if (node.Dimensions.Count == 0) return 0;
            uint bytes = Width(Resolve(node.Target), depth + 1);
            if (bytes == 0) return 0;
            foreach (uint count in node.Dimensions)
            {
                if (count == 0 || (ulong)bytes * count > (ulong)root.Size) return 0;
                bytes *= count;
            }
            return node.Size == 0 || bytes == node.Size ? bytes : 0;
        }

        var type = Resolve(reference);
        if (type == null || Width(type, 0) != root.Size) return null;
        if (type.Tag == BaseTag)
            return Scalar(type) is { } kind ? [root with { Type = kind }] : null;

        var group = new LyLinkContainer(root.Name, root.Address, root.Size, type.Tag == ArrayTag);
        var leaves = new List<LyLinkSymbol>();
        bool AddFields(Node node, uint offset, uint size, string path, int depth)
        {
            if (depth > 24 || --limits.Steps < 0 || path.Length > 1536 ||
                (ulong)offset + size > (ulong)root.Size) return false;
            if (node.Tag == BaseTag)
            {
                if (Scalar(node) is not { } kind) return true;
                if (leaves.Count >= MaxMembers || --limits.Leaves < 0 ||
                    (limits.Characters -= path.Length) < 0) return false;
                leaves.Add(root with { Name = path, Address = root.Address + offset, Size = (int)size,
                    Type = kind, Container = group });
                return true;
            }
            if (node.Tag == StructureTag)
            {
                foreach (var field in node.Fields)
                {
                    if (--limits.Steps < 0) return false;
                    var child = Resolve(field.Reference);
                    if (child == null) continue; // e.g. pointers, unions and non-scalar types
                    uint width = Width(child, depth + 1);
                    if (width == 0 || (ulong)field.Offset + width > size ||
                        !AddFields(child, offset + field.Offset, width, path + "." + field.Name, depth + 1))
                        return false;
                }
                return true;
            }
            var element = Resolve(node.Target);
            if (element == null) return false;
            uint stride = Width(element, depth + 1);
            if (stride == 0 || size / stride > MaxMembers) return false;
            for (uint index = 0; index < size / stride; index++)
            {
                string suffix = "";
                uint remaining = index;
                for (int d = node.Dimensions.Count - 1; d >= 0; d--)
                {
                    suffix = $"[{remaining % node.Dimensions[d]}]" + suffix;
                    remaining /= node.Dimensions[d];
                }
                if (!AddFields(element, offset + index * stride, stride, path + suffix, depth + 1)) return false;
            }
            return true;
        }

        if (!AddFields(type, 0, (uint)root.Size, root.Name, 0)) return [];
        leaves.Sort((a, b) => a.Address.CompareTo(b.Address));
        for (int i = 1; i < leaves.Count; i++)
            if (leaves[i].Address < leaves[i - 1].Address + leaves[i - 1].Size) return [];
        return [.. leaves];
    }
}
