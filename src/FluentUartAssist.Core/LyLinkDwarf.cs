using System.Buffers.Binary;

namespace FluentUartAssist.Core;

// Optional DWARF32 type hints. Never synthesize symbols from debug info, evaluate
// expressions or follow a reference outside its own compilation unit.
internal static class LyLinkDwarf
{
    private readonly record struct Attribute(uint Name, uint Form, uint Constant);
    private sealed record Abbrev(uint Tag, Attribute[] Attributes);
    private readonly record struct Node(uint Target, uint Size, uint Encoding);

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
    }

    internal static void Annotate(LyLinkSymbol[] symbols, ReadOnlySpan<byte> info, ReadOnlySpan<byte> abbrev,
        ReadOnlySpan<byte> addresses)
    {
        if (info.IsEmpty || abbrev.IsEmpty) return;
        var objects = symbols.ToDictionary(s => s.Address);
        var hints = new Dictionary<uint, ValueTypeCode?>();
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
                Unit(body, (uint)offset, abbrev, addresses, objects, hints, ref budget);
            }
            catch (InvalidDataException)
            {
                // Corrupt/unsupported optional data doesn't invalidate an independently verified symbol table.
                if (units.Position <= offset + 4) break;
            }
        }
        for (int i = 0; i < symbols.Length; i++)
            if (hints.TryGetValue(symbols[i].Address, out var type) && type.HasValue)
                symbols[i] = symbols[i] with { Type = type };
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
            r.Byte(); // DW_CHILDREN
            var fields = new List<Attribute>();
            while (true)
            {
                uint name = r.Leb(), form = r.Leb();
                if (name == 0 && form == 0) break;
                if (--budget < 0 || name == 0 || form == 0 || fields.Count >= 256) throw new InvalidDataException();
                fields.Add(new(name, form, form == 0x21 ? r.Leb() : 0)); // DW_FORM_implicit_const
            }
            if (!table.TryAdd(id, new(tag, [.. fields]))) throw new InvalidDataException();
        }
        return table;
    }

    private static void Unit(ReadOnlySpan<byte> body, uint unitOffset, ReadOnlySpan<byte> abbrev,
        ReadOnlySpan<byte> addresses, Dictionary<uint, LyLinkSymbol> objects,
        Dictionary<uint, ValueTypeCode?> hints, ref int budget)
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
        uint? addressBase = null;
        while (r.More)
        {
            if (--budget < 0 || types.Count + variables.Count >= 200_000) throw new InvalidDataException();
            uint position = (uint)r.Position + 4;
            uint id = r.Leb();
            if (id == 0) continue;
            if (!table.TryGetValue(id, out var item)) throw new InvalidDataException();
            uint reference = 0, size = 0, encoding = 0;
            uint? address = null;
            foreach (var field in item.Attributes)
            {
                if (--budget < 0) throw new InvalidDataException();
                uint form = field.Form == 0x16 ? r.Leb() : field.Form;
                if (form is 3 or 4 or 9 or 10 or 0x18) // DW_FORM_block*, DW_FORM_exprloc
                {
                    uint length = form switch { 3 => r.Word(), 4 => r.Dword(), 10 => r.Byte(), _ => r.Leb() };
                    var block = r.Take(length);
                    if (item.Tag == 0x34 && field.Name == 2)
                        address = Location(block, addresses, addressBase);
                    continue;
                }
                uint value = Number(ref r, form, field.Constant);
                switch (field.Name)
                {
                    case 0x49 when form is >= 0x11 and <= 0x15: reference = value; break; // DW_AT_type
                    case 0x49 when form == 0x10 && value >= unitOffset: reference = value - unitOffset; break;
                    case 0x0b: size = value; break;
                    case 0x3e: encoding = value; break;
                    case 0x73 when item.Tag == 0x11: addressBase = value; break;
                }
            }
            switch (item.Tag)
            {
                case 0x24: types[position] = new(0, size, encoding); break; // base_type
                case 0x16 or 0x26 or 0x35 or 0x37 or 0x47: // typedef and qualifiers
                    types[position] = new(reference, 0, 0);
                    break;
                case 0x34 when address is uint a && objects.ContainsKey(a):
                    variables.Add((a, reference));
                    break;
            }
        }
        foreach (var (address, reference) in variables)
        {
            uint next = reference;
            for (int depth = 0; depth < 24 && types.TryGetValue(next, out var node); depth++)
            {
                if (node.Target != 0) { next = node.Target; continue; }
                if (objects[address].Size != node.Size || Scalar(node) is not { } type) break;
                hints[address] = hints.TryGetValue(address, out var prior) && prior != type ? null : type;
                break;
            }
        }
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
            case 7 or 0x14 or 0x20 or 0x24: r.Take(8); return 0;
            case 8: while (r.Byte() != 0) { } return 0;
            case 0x0d or 0x0f or 0x15 or 0x1a or 0x1b or 0x22 or 0x23: return r.Leb();
            case 0x19: return 1;
            case 0x1e: r.Take(16); return 0;
            case 0x21: return constant;
            case 0x27 or 0x2b: r.Take(3); return 0;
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
