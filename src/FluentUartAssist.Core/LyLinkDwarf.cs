using System.Buffers.Binary;
using System.Text;

namespace FluentUartAssist.Core;

// Optional DWARF32 type information. A verified ELF object is the only possible root.
// Never evaluate arbitrary location programs or follow pointers/CU-external references.
internal static partial class LyLinkDwarf
{
    private readonly record struct Attribute(uint Name, uint Form, uint Constant);
    private sealed record Abbrev(uint Tag, bool Children, Attribute[] Attributes);
    private const uint ArrayTag = 1, MemberTag = 0x0d, StructureTag = 0x13, RangeTag = 0x21, BaseTag = 0x24;
    private sealed class Node(uint tag, uint target, uint size, uint encoding)
    {
        public uint Tag => tag;
        public uint Target => target;
        public uint Size => size;
        public uint Encoding => encoding;
        public List<(string Name, uint Offset, uint Reference)> Fields { get; } = [];
        public List<uint> Dimensions { get; } = [];
        public bool Unsupported;
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        public int Position { get; private set; }
        public bool More => Position < _bytes.Length;

        public ReadOnlySpan<byte> Take(uint count)
        {
            if (count > _bytes.Length - Position) throw new InvalidDataException();
            int start = Position;
            Position += (int)count;
            return _bytes[start..Position];
        }

        public uint Byte() => Take(1)[0];
        public uint Word() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint Dword() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public string Text()
        {
            int length = _bytes[Position..].IndexOf((byte)0);
            if (length < 0) throw new InvalidDataException();
            return FieldName(Take((uint)length + 1));
        }

        public uint Leb()
        {
            uint result = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                uint b = Byte();
                if (shift == 28 && b > 0x0f) throw new InvalidDataException();
                result |= (b & 127) << shift;
                if (b < 128) return result;
            }
            throw new InvalidDataException();
        }

        // DW_FORM_sdata and implicit_const use signed LEB128. A negative value
        // cannot be a supported byte offset, size, count or zero-based bound.
        public uint NonNegative()
        {
            long value = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                uint next = Byte();
                value |= (long)(next & 127) << shift;
                if (next < 128) return (next & 64) != 0 || value > uint.MaxValue ? uint.MaxValue : (uint)value;
            }
            throw new InvalidDataException();
        }
    }

    internal static LyLinkSymbol[] Expand(LyLinkSymbol[] symbols, ReadOnlySpan<byte> info, ReadOnlySpan<byte> abbrev,
        ReadOnlySpan<byte> addresses, ReadOnlySpan<byte> strings, ReadOnlySpan<byte> offsets)
    {
        if (symbols.Length == 0 || info.IsEmpty || abbrev.IsEmpty)
            return symbols.Where(s => s.Size is 1 or 2 or 4 or 8).ToArray();
        var objects = symbols.ToDictionary(s => s.Address);
        var hints = new Dictionary<uint, LyLinkSymbol[]?>();
        var bounds = new Limits();
        // Also bound work on repeated abbreviation tables and zero-width attribute forms.
        int budget = 3_000_000;
        var units = new Reader(info);
        while (units.More && --budget > 0)
        {
            int offset = units.Position;
            try
            {
                uint length = units.Dword();
                var body = units.Take(length);
                Unit(body, (uint)offset, abbrev, addresses, strings, offsets, objects, hints, bounds, ref budget);
            }
            catch (InvalidDataException)
            {
                // Corrupt/unsupported optional data doesn't invalidate an independently verified symbol table.
                if (units.Position <= offset + 4) break;
            }
        }
        // Prefer explicitly named ELF objects over an alias at a member address.
        var result = new Dictionary<uint, LyLinkSymbol>();
        foreach (var symbol in symbols)
        {
            if (hints.TryGetValue(symbol.Address, out var leaves) && leaves != null)
            {
                foreach (var leaf in leaves)
                    if (leaf.Address == symbol.Address || !objects.ContainsKey(leaf.Address))
                        result.TryAdd(leaf.Address, leaf);
            }
            else if (symbol.Size is 1 or 2 or 4 or 8) result.TryAdd(symbol.Address, symbol);
        }
        return result.Values.OrderBy(s => s.Address).Take(65536).ToArray();
    }

    private static Dictionary<uint, Abbrev> Abbreviations(ReadOnlySpan<byte> bytes, ref int budget)
    {
        var table = new Dictionary<uint, Abbrev>();
        var r = new Reader(bytes);
        while (true)
        {
            uint id = r.Leb();
            if (id == 0) break;
            if (--budget < 0 || table.Count >= 8192) throw new InvalidDataException();
            uint tag = r.Leb();
            bool children = r.Byte() != 0; // DW_CHILDREN
            var fields = new List<Attribute>();
            while (true)
            {
                uint name = r.Leb(), form = r.Leb();
                if (name == 0 && form == 0) break;
                if (--budget < 0 || name == 0 || form == 0 || fields.Count >= 256) throw new InvalidDataException();
                fields.Add(new(name, form, form == 0x21 ? r.NonNegative() : 0)); // DW_FORM_implicit_const
            }
            if (!table.TryAdd(id, new(tag, children, [.. fields]))) throw new InvalidDataException();
        }
        return table;
    }

    private static void Unit(ReadOnlySpan<byte> body, uint unitOffset, ReadOnlySpan<byte> abbrev,
        ReadOnlySpan<byte> addresses, ReadOnlySpan<byte> strings, ReadOnlySpan<byte> offsets,
        Dictionary<uint, LyLinkSymbol> objects, Dictionary<uint, LyLinkSymbol[]?> hints, Limits bounds, ref int budget)
    {
        var r = new Reader(body);
        uint version = r.Word();
        if (version is < 2 or > 5) return;
        if (version == 5 && (r.Byte() != 1 || r.Byte() != 4)) return; // DW_UT_compile, 32-bit addresses
        uint tableOffset = r.Dword();
        if (version < 5 && r.Byte() != 4 || tableOffset >= abbrev.Length) return;
        var table = Abbreviations(abbrev[(int)tableOffset..], ref budget);
        var types = new Dictionary<uint, Node>();
        var variables = new List<(uint Address, uint Reference)>();
        var parents = new Stack<Node?>();
        uint? addressBase = null, stringBase = null;
        while (r.More)
        {
            if (--budget < 0 || types.Count + variables.Count >= 200_000) throw new InvalidDataException();
            uint position = (uint)r.Position + 4;
            uint id = r.Leb();
            if (id == 0)
            {
                if (!parents.TryPop(out _)) throw new InvalidDataException();
                continue;
            }
            if (!table.TryGetValue(id, out var item)) throw new InvalidDataException();
            uint reference = 0, size = 0, encoding = 0;
            uint? address = null, memberOffset = null, count = null, upper = null;
            bool unsupported = false;
            string name = "";
            foreach (var field in item.Attributes)
            {
                if (--budget < 0) throw new InvalidDataException();
                uint form = field.Form == 0x16 ? r.Leb() : field.Form;
                if (field.Name is 0x0c or 0x0d or 0x2e or 0x51 or 0x6b) // bit fields and non-default stride
                    unsupported = true;
                if (form is 3 or 4 or 9 or 10 or 0x18) // DW_FORM_block*, DW_FORM_exprloc
                {
                    uint length = form switch { 3 => r.Word(), 4 => r.Dword(), 10 => r.Byte(), _ => r.Leb() };
                    var block = r.Take(length);
                    if (item.Tag == 0x34 && field.Name == 2)
                        address = Location(block, addresses, addressBase);
                    else if (field.Name == 0x38 && block is [0x23, ..]) // DW_OP_plus_uconst
                    {
                        var valueReader = new Reader(block[1..]);
                        uint offset = valueReader.Leb();
                        if (!valueReader.More) memberOffset = offset;
                    }
                    else if (field.Name is 0x22 or 0x2f or 0x37) unsupported = true;
                    continue;
                }
                if (form == 8)
                {
                    string valueText = r.Text();
                    if (item.Tag == MemberTag && field.Name == 3) name = valueText;
                    continue;
                }
                uint value = Number(ref r, form, field.Constant);
                bool constant = form is 5 or 6 or 7 or 0x0b or 0x0d or 0x0f or 0x21;
                switch (field.Name)
                {
                    case 3 when item.Tag == MemberTag:
                        name = LookupName(strings, offsets, stringBase, form, value);
                        break;
                    case 0x49 when form is >= 0x11 and <= 0x15: reference = value; break; // DW_AT_type
                    case 0x49 when form == 0x10 && value >= unitOffset: reference = value - unitOffset; break;
                    case 0x0b when constant: size = value; break;
                    case 0x3e when constant: encoding = value; break;
                    case 0x73 when item.Tag == 0x11: addressBase = value; break;
                    case 0x72 when item.Tag == 0x11: stringBase = value; break;
                    case 0x38 when constant: memberOffset = value; break;
                    case 0x09 or 0x22 when !constant || value != 0: unsupported = true; break; // ordering, lower bound
                    case 0x2f when constant: upper = value; break;
                    case 0x37 when constant: count = value; break;
                }
            }
            parents.TryPeek(out var parent);
            Node? node = null;
            switch (item.Tag)
            {
                case BaseTag or ArrayTag or StructureTag:
                case 0x16 or 0x26 or 0x35 or 0x37 or 0x47: // typedef and qualifiers
                    types[position] = node = new(item.Tag, reference, size, encoding) { Unsupported = unsupported };
                    break;
                case MemberTag when parent?.Tag == StructureTag:
                    if (!unsupported && name.Length > 0 && memberOffset.HasValue && reference != 0)
                    {
                        if ((bounds.FieldCharacters -= name.Length) < 0) throw new InvalidDataException();
                        parent.Fields.Add((name, memberOffset.Value, reference));
                    }
                    break;
                case RangeTag when parent?.Tag == ArrayTag:
                    if (unsupported || count.HasValue && upper.HasValue || upper == uint.MaxValue ||
                        !count.HasValue && !upper.HasValue || parent.Dimensions.Count >= 8)
                        parent.Unsupported = true;
                    else parent.Dimensions.Add(count ?? (upper!.Value + 1));
                    break;
                case 0x34 when address is uint a && objects.ContainsKey(a):
                    variables.Add((a, reference));
                    break;
            }
            if (item.Children)
            {
                if (parents.Count == 128) throw new InvalidDataException();
                parents.Push(node);
            }
        }
        if (parents.Count != 0) throw new InvalidDataException();
        foreach (var (address, reference) in variables)
        {
            var leaves = ResolveObject(objects[address], types, reference, bounds);
            if (leaves == null) continue;
            if (!hints.TryGetValue(address, out var prior)) hints.Add(address, leaves);
            else if (prior != null && !prior.SequenceEqual(leaves)) hints[address] = null;
        }
    }

    private static string LookupName(ReadOnlySpan<byte> strings, ReadOnlySpan<byte> offsets,
        uint? stringBase, uint form, uint value)
    {
        if (form is 0x1a or >= 0x25 and <= 0x28) // DW_FORM_strx*
        {
            if (!stringBase.HasValue) return "";
            ulong entry = stringBase.Value + value * 4UL;
            if (entry + 4 > (ulong)offsets.Length) return "";
            value = BinaryPrimitives.ReadUInt32LittleEndian(offsets[(int)entry..]);
        }
        else if (form != 0x0e) return ""; // DW_FORM_strp
        return value < strings.Length ? FieldName(strings[(int)value..]) : "";
    }

    private static string FieldName(ReadOnlySpan<byte> bytes)
    {
        int length = bytes[..Math.Min(bytes.Length, 257)].IndexOf((byte)0);
        if (length <= 0) return "";
        string name = Encoding.UTF8.GetString(bytes[..length]);
        return name.Any(c => char.IsControl(c) || c is '.' or '[' or ']' or '\uFFFD') ? "" : name;
    }

    private static uint? Location(ReadOnlySpan<byte> block, ReadOnlySpan<byte> addresses, uint? addressBase)
    {
        if (block.Length == 5 && block[0] == 0x03) return BinaryPrimitives.ReadUInt32LittleEndian(block[1..]); // DW_OP_addr
        if (block.Length < 2 || block[0] != 0xa1 || addressBase == null) return null; // DW_OP_addrx
        var r = new Reader(block[1..]);
        ulong offset = addressBase.Value + r.Leb() * 4UL;
        return r.More || offset + 4 > (ulong)addresses.Length ? null :
            BinaryPrimitives.ReadUInt32LittleEndian(addresses[(int)offset..]);
    }

    private static uint Number(ref Reader r, uint form, uint constant)
    {
        switch (form)
        {
            case 0x0b or 0x0c or 0x11 or 0x25 or 0x29: return r.Byte();
            case 5 or 0x12 or 0x26 or 0x2a: return r.Word();
            case 1 or 6 or 0x0e or 0x10 or 0x13 or 0x17 or 0x1c or 0x1d or 0x1f or 0x28 or 0x2c: return r.Dword();
            case 7 or 0x14:
                ulong wide = BinaryPrimitives.ReadUInt64LittleEndian(r.Take(8));
                return wide > uint.MaxValue ? uint.MaxValue : (uint)wide;
            case 0x20 or 0x24: r.Take(8); return 0;
            case 0x0d: return r.NonNegative();
            case 0x0f or 0x15 or 0x1a or 0x1b or 0x22 or 0x23: return r.Leb();
            case 0x19: return 1;
            case 0x1e: r.Take(16); return 0;
            case 0x21: return constant;
            case 0x27 or 0x2b: return r.Word() | r.Byte() << 16;
            default: throw new InvalidDataException();
        }
    }

    private static ValueTypeCode? Scalar(Node node) => (node.Encoding, node.Size) switch
    {
        (2, 1) => ValueTypeCode.Bool,
        (4, 4) => ValueTypeCode.Float32, (4, 8) => ValueTypeCode.Float64,
        (5 or 6, 1) => ValueTypeCode.Int8, (5, 2) => ValueTypeCode.Int16,
        (5, 4) => ValueTypeCode.Int32, (5, 8) => ValueTypeCode.Int64,
        (7 or 8, 1) => ValueTypeCode.UInt8, (7, 2) => ValueTypeCode.UInt16,
        (7, 4) => ValueTypeCode.UInt32, (7, 8) => ValueTypeCode.UInt64,
        _ => null
    };
}
