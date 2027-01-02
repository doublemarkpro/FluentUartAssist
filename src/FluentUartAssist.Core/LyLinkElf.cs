using System.Buffers.Binary;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkContainer(string Name, uint Address, int Size, bool IsArray);

public sealed record LyLinkSymbol(string Name, uint Address, int Size, bool IsStatic, string Section,
    ValueTypeCode? Type = null, LyLinkContainer? Container = null);

public sealed record LyLinkFlashSegment(uint Address, byte[] Data);

/// <summary>Parse a local executable only. Neither ELF nor DWARF supplies a trusted device memory map.
/// The caller must check the complete ranges against the identified MCU before any target access.</summary>
public sealed partial record LyLinkElf(LyLinkSymbol[] Symbols, LyLinkFlashSegment[] FlashSegments)
{
    public uint? RttAddress { get; private init; }
    private const int MaxBytes = 64 * 1024 * 1024;
    private const uint Progbits = 1, Symtab = 2, Strtab = 3, Nobits = 8, Dynsym = 11;
    private const uint Write = 1, Alloc = 2, Execute = 4, Tls = 0x400, Compressed = 0x800;
    private readonly record struct Section(uint Type, uint Flags, uint Address, uint Offset, uint Size,
        uint Link, uint EntrySize, string Name = "");

    public static LyLinkElf Load(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".elf" or ".axf"))
            throw new InvalidDataException("请选择 ARM 可执行文件（.elf 或 .axf）。");
        return Parse(FirmwareFile.ReadLimited(path, MaxBytes));
    }

    public static LyLinkElf Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is < 52 or > MaxBytes || !data.AsSpan(0, 7).SequenceEqual("\u007fELF\x01\x01\x01"u8) ||
            U16(data, 16) != 2 || U16(data, 18) != 40 || U32(data, 20) != 1 || U16(data, 40) != 52)
            throw new InvalidDataException("需要 32 位小端 ARM ELF 可执行文件，最大 64 MiB。");

        int phCount = U16(data, 44), shCount = U16(data, 48), nameTable = U16(data, 50);
        int ph = Table(data, 28, 42, phCount, 32, 1024);
        int sh = Table(data, 32, 46, shCount, 40, 16384);
        if (phCount == 0 && shCount == 0 || ph < sh + shCount * 40 && sh < ph + phCount * 32)
            throw new InvalidDataException("ELF 程序头或节表缺失或重叠。");
        var flash = Segments(data, ph, phCount);
        if (shCount == 0 && nameTable == 0) return new([], flash);

        var sections = new Section[shCount];
        for (int i = 0, p = sh; i < shCount; i++, p += 40)
        {
            var s = new Section(U32(data, p + 4), U32(data, p + 8), U32(data, p + 12), U32(data, p + 16),
                U32(data, p + 20), U32(data, p + 24), U32(data, p + 36));
            if (i == 0 && s.Type != 0 || s.Type != Nobits && (ulong)s.Offset + s.Size > (ulong)data.Length ||
                (s.Flags & Alloc) != 0 && (ulong)s.Address + s.Size > 1UL << 32)
                throw new InvalidDataException("ELF 节偏移、大小或地址越界。");
            sections[i] = s;
        }
        if (nameTable != 0)
        {
            var names = Strings(data, sections, (uint)nameTable);
            for (int i = 0; i < shCount; i++)
                sections[i] = sections[i] with { Name = Name(names, U32(data, sh + 40 * i)) };
        }

        var objects = Objects(data, sections);
        var symbols = LyLinkDwarf.Expand(objects, Debug(".debug_info"), Debug(".debug_abbrev"),
            Debug(".debug_addr"), Debug(".debug_str"), Debug(".debug_str_offsets"));
        var rtt = objects.Where(s => s.Name == "_SEGGER_RTT").ToArray();
        return new(symbols, flash) { RttAddress = rtt.Length == 1 ? rtt[0].Address : null };

        ReadOnlySpan<byte> Debug(string name)
        {
            var s = sections.FirstOrDefault(s => s.Name == name && s.Type == Progbits && (s.Flags & Compressed) == 0);
            return data.AsSpan((int)s.Offset, (int)s.Size);
        }
    }

    private static ushort U16(byte[] data, int p) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
    private static uint U32(byte[] data, int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));

    private static int Table(byte[] data, int offsetField, int sizeField, int count, int stride, int max)
    {
        uint offset = U32(data, offsetField);
        if (count == 0 && offset == 0) return 0;
        if (count == 0 || count > max || U16(data, sizeField) != stride || offset < 52 ||
            (ulong)offset + (uint)(stride * count) > (ulong)data.Length)
            throw new InvalidDataException("ELF 表偏移、项数或记录长度无效。");
        return (int)offset;
    }

    private static bool Ram(uint start, uint length) =>
        start is >= 0x20000000 and < 0x40000000 && length <= 0x40000000 - start ||
        start is >= 0x10000000 and < 0x10100000 && length <= 0x10100000 - start;

    private static LyLinkFlashSegment[] Segments(byte[] data, int p, int count)
    {
        // File-backed physical addresses only. A writable .data segment may execute in
        // RAM but has initial values stored in Flash. The zero-fill tail is never compared.
        var blocks = new List<(uint Address, int Offset, int Size)>();
        long bytes = 0;
        bool hasCode = false;
        for (int i = 0; i < count; i++, p += 32)
        {
            if (U32(data, p) != 1) continue; // PT_LOAD
            uint offset = U32(data, p + 4), vma = U32(data, p + 8), lma = U32(data, p + 12);
            uint size = U32(data, p + 16), memory = U32(data, p + 20), flags = U32(data, p + 24);
            if (size > memory || (ulong)vma + memory > 1UL << 32 || (ulong)lma + size > 1UL << 32 ||
                size > 0 && (ulong)offset + size > (ulong)data.Length)
                throw new InvalidDataException("ELF 加载段超出文件或地址范围。");
            if (size == 0 || lma >= 0x20000000 || (flags & 4) == 0) continue;
            bool executable = (flags & 1) != 0;
            // GCC can combine .text and writable startup tables into a single RWX Flash load.
            // Keep that complete load for matching, never just the separate RAM initializers.
            bool mixedCode = executable && lma == vma && lma is >= 0x08000000 and < 0x08200000;
            if ((flags & 2) != 0 && !mixedCode && (lma == vma || !Ram(vma, memory))) continue;
            if (size > 0x20000000 - lma || (bytes += size) > MaxBytes)
                throw new InvalidDataException("ELF 可比对加载段过大或跨越代码区。");
            hasCode |= executable;
            blocks.Add((lma, (int)offset, (int)size));
        }

        var result = new List<LyLinkFlashSegment>();
        foreach (var block in blocks.OrderBy(b => b.Address))
        {
            var bytesInFile = data.AsSpan(block.Offset, block.Size);
            if (result.Count > 0)
            {
                var prior = result[^1];
                if (prior.Address == block.Address && bytesInFile.SequenceEqual(prior.Data)) continue;
                if (block.Address < prior.Address + prior.Data.Length)
                    throw new InvalidDataException("ELF 加载段的物理地址重叠。");
            }
            result.Add(new(block.Address, bytesInFile.ToArray()));
        }
        return hasCode ? result.ToArray() : [];
    }

    private static ReadOnlySpan<byte> Strings(byte[] data, Section[] sections, uint index)
    {
        if (index >= sections.Length || sections[index] is not { Type: Strtab, Size: > 0 } table ||
            (table.Flags & Compressed) != 0)
            throw new InvalidDataException("ELF 字符串表索引无效。");
        var names = data.AsSpan((int)table.Offset, (int)table.Size);
        if (names[0] != 0 || names[^1] != 0) throw new InvalidDataException("ELF 字符串表不完整。");
        return names;
    }

    private static string Name(ReadOnlySpan<byte> names, uint index)
    {
        if (index >= names.Length) throw new InvalidDataException("ELF 名称超出字符串表。");
        var text = names[(int)index..];
        // Bound work per entry even when a malformed table references a very long suffix repeatedly.
        int n = text[..Math.Min(text.Length, 1025)].IndexOf((byte)0);
        if (n < 0) return "";
        string name = Encoding.UTF8.GetString(text[..n]);
        return name.Any(char.IsControl) ? "" : name;
    }

    private static LyLinkSymbol[] Objects(byte[] data, Section[] sections)
    {
        var variables = new Dictionary<uint, (int Rank, LyLinkSymbol Symbol)>();
        uint remaining = 500_000;
        int nameBudget = 8 * 1024 * 1024;
        foreach (var table in sections)
        {
            if (table.Type is not (Symtab or Dynsym)) continue;
            if (table.EntrySize != 16 || table.Size % 16 != 0 || table.Size / 16 > remaining ||
                (table.Flags & Compressed) != 0)
                throw new InvalidDataException("ELF 符号表过大或格式无效。");
            remaining -= table.Size / 16;
            var strings = Strings(data, sections, table.Link);
            int end = (int)(table.Offset + table.Size);
            for (int pos = (int)table.Offset; pos < end; pos += 16)
            {
                byte info = data[pos + 12];
                int bind = info >> 4, section = U16(data, pos + 14);
                uint address = U32(data, pos + 4), size = U32(data, pos + 8);
                // Larger objects are candidates only. DWARF must prove the extent of each
                // scalar field before it can appear in the list passed to the SWD reader.
                if ((info & 15) != 1 || bind > 2 || size is 0 or > 4 * 1024 * 1024 ||
                    section == 0 || section >= 0xff00) continue;
                if (section >= sections.Length) throw new InvalidDataException("ELF 变量所属节无效。");
                var s = sections[section];
                if (s.Type is not (Progbits or Nobits) ||
                    (s.Flags & (Write | Alloc | Execute | Tls | Compressed)) != (Write | Alloc) ||
                    !Ram(s.Address, s.Size)) continue;
                if (address < s.Address || (ulong)address + size > (ulong)s.Address + s.Size)
                    throw new InvalidDataException("ELF 变量越过所属 RAM 节。");
                string name = Name(strings, U32(data, pos));
                if (string.IsNullOrWhiteSpace(name)) continue;
                if ((nameBudget -= name.Length) < 0) throw new InvalidDataException("ELF 变量名称总长度过大。");
                // Aliases share one watch address. Keep distinct statics of the same name at different addresses.
                int rank = bind switch { 1 => 0, 2 => 1, _ => 2 };
                if (variables.TryGetValue(address, out var prior) &&
                    (prior.Rank < rank || prior.Rank == rank && string.CompareOrdinal(prior.Symbol.Name, name) <= 0)) continue;
                variables[address] = (rank, new(name, address, (int)size, bind == 0, s.Name));
                if (variables.Count > 65536) throw new InvalidDataException("ELF 变量过多。");
            }
        }
        return variables.Values.Select(v => v.Symbol).OrderBy(s => s.Address).ToArray();
    }
}
