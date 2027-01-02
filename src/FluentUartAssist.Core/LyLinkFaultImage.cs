using System.Text;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FluentUartAssist.Core;

internal readonly record struct LyLinkFaultRange(uint Start, uint End, string Name, int Line = 0);

public sealed class LyLinkFaultImage
{
    readonly LyLinkFlashSegment[] segments;
    readonly LyLinkFaultRange[] functions, lines;
    public int FunctionCount => functions.Length;
    public string CodeId { get; }
    public int LineCount => lines.Length;

    internal LyLinkFaultImage(LyLinkFlashSegment[] flash, IEnumerable<LyLinkFaultRange> names,
        IEnumerable<LyLinkFaultRange> locations)
    {
        segments = flash;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        foreach (var part in flash.OrderBy(x => x.Address))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header, part.Address);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], part.Data.Length);
            hash.AppendData(header);
            hash.AppendData(part.Data);
        }
        CodeId = Convert.ToHexString(hash.GetHashAndReset());
        functions = names.OrderBy(n => n.Start).ToArray();
        lines = locations.OrderBy(n => n.Start).ToArray();
    }

    public static LyLinkFaultImage Load(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".elf" or ".axf"))
            throw new InvalidDataException("请选择带调试信息的 ARM ELF / AXF。");
        return LyLinkElf.ParseFaultImage(FirmwareFile.ReadLimited(path, 64 * 1024 * 1024));
    }

    internal void Verify(int capacityKiB, Action<uint, byte[]> readWords, Action guard)
    {
        uint limit = capacityKiB switch { 256 => 0x08040000, 512 => 0x08080000, _ => 0 };
        if (segments.Sum(s => (long)s.Data.Length) < 16 || segments.Any(s => s.Address < 0x08000000 ||
            s.Data.Length == 0 || (ulong)s.Address + (uint)s.Data.Length > limit))
            throw new InvalidDataException("ELF 缺少可核对的代码段，或加载段超出目标 Flash。未请求停核。");
        foreach (var segment in segments)
        {
            uint start = segment.Address & ~3u;
            int offset = (int)(segment.Address - start);
            byte[] data = new byte[(segment.Data.Length + offset + 3) & ~3];
            for (int pos = 0; pos < data.Length; pos += 16384)
            {
                guard();
                var buffer = new byte[Math.Min(16384, data.Length - pos)];
                readWords(start + (uint)pos, buffer);
                buffer.CopyTo(data, pos);
            }
            if (!segment.Data.AsSpan().SequenceEqual(data.AsSpan(offset, segment.Data.Length)))
                throw new InvalidDataException($"ELF 与目标固件不匹配（段 0x{segment.Address:X8}）。未请求停核。");
        }
    }

    public string Resolve(uint address)
    {
        address &= ~1u;
        if (!segments.Any(s => address >= s.Address && address - s.Address < s.Data.Length)) return "";
        LyLinkFaultRange? Find(LyLinkFaultRange[] ranges)
        {
            int first = 0, end = ranges.Length;
            while (first < end)
            {
                int mid = first + (end - first) / 2;
                if (ranges[mid].Start <= address) first = mid + 1;
                else end = mid;
            }
            return first > 0 && address < ranges[first - 1].End ? ranges[first - 1] : null;
        }
        string function = Find(functions)?.Name ?? "";
        if (Find(lines) is not { } line) return function;
        return (function.Length > 0 ? function + "  ·  " : "") + $"{line.Name}:{line.Line}";
    }
}

public sealed partial record LyLinkElf
{
    internal static LyLinkFaultImage ParseFaultImage(byte[] data)
    {
        // The normal ELF parser validates table bounds, strides, symbol links and load segments.
        var elf = Parse(data);
        if (elf.FlashSegments.Length == 0) throw new InvalidDataException("ELF 不含可核对的 Flash 代码段。");
        int sh = (int)U32(data, 32), count = U16(data, 48), index = U16(data, 50);
        var sections = new Section[count];
        for (int i = 0, p = sh; i < count; i++, p += 40)
            sections[i] = new(U32(data, p + 4), U32(data, p + 8), U32(data, p + 12), U32(data, p + 16),
                U32(data, p + 20), U32(data, p + 24), U32(data, p + 36));
        if (index != 0)
        {
            var names = Strings(data, sections, (uint)index);
            for (int i = 0; i < count; i++)
                sections[i] = sections[i] with { Name = Name(names, U32(data, sh + 40 * i)) };
        }
        var functions = new List<LyLinkFaultRange>();
        int budget = 4 * 1024 * 1024;
        foreach (var table in sections)
        {
            if (table.Type is not (Symtab or Dynsym)) continue;
            var names = Strings(data, sections, table.Link);
            for (int p = (int)table.Offset; p < table.Offset + table.Size; p += 16)
            {
                int section = U16(data, p + 14);
                if ((data[p + 12] & 15) != 2 || section >= count || (sections[section].Flags & Execute) == 0) continue;
                uint start = U32(data, p + 4) & ~1u, size = U32(data, p + 8);
                if (size == 0 || start < sections[section].Address ||
                    (ulong)start + size > (ulong)sections[section].Address + sections[section].Size) continue;
                string name = Name(names, U32(data, p));
                if (name.Length == 0) continue;
                if ((budget -= name.Length + 32) < 0) throw new InvalidDataException("ELF 函数表过大。");
                functions.Add(new(start, start + size, name));
            }
        }
        ReadOnlySpan<byte> Debug(string name)
        {
            var s = sections.FirstOrDefault(s => s.Name == name && s.Type == Progbits && (s.Flags & Compressed) == 0);
            return data.AsSpan((int)s.Offset, (int)s.Size);
        }
        var locations = LyLinkDwarf.FaultLines(Debug(".debug_line"), Debug(".debug_line_str"), Debug(".debug_str"));
        if (locations.Count + functions.Count == 0)
            throw new InvalidDataException("没有可识别的函数或源码行号。请使用包含调试信息的 ELF，或移除文件后采集原始寄存器。");
        return new(elf.FlashSegments, functions, locations);
    }
}

internal static partial class LyLinkDwarf
{
    internal static List<LyLinkFaultRange> FaultLines(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> lineStrings,
        ReadOnlySpan<byte> strings)
    {
        var rows = new List<LyLinkFaultRange>();
        int budget = 1_500_000;
        var outer = new Reader(bytes);
        while (bytes.Length - outer.Position >= 4 && budget > 0)
        {
            int start = rows.Count;
            try
            {
                uint n = outer.Dword();
                if (n > bytes.Length - outer.Position) break;
                ReadProgram(outer.Take(n), lineStrings, strings, rows, ref budget);
            }
            catch (Exception e) when (e is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
            {
                rows.RemoveRange(start, rows.Count - start);
            }
        }
        return rows;
    }

    static string LineText(ref Reader r)
    {
        Span<byte> buffer = stackalloc byte[1024];
        for (int i = 0; i < buffer.Length; ++i)
        {
            uint b = r.Byte();
            if (b == 0)
            {
                string name = Encoding.UTF8.GetString(buffer[..i]);
                return name.Any(char.IsControl) ? "" : name;
            }
            buffer[i] = (byte)b;
        }
        throw new InvalidDataException();
    }

    static int SignedLeb(ref Reader r)
    {
        long n = 0;
        for (int i = 0; i <= 28; i += 7)
        {
            uint b = r.Byte();
            n |= (long)(b & 127) << i;
            if ((b & 128) == 0) return checked((int)((b & 64) != 0 ? n - (1L << (i + 7)) : n));
        }
        throw new InvalidDataException();
    }

    static void LineTable(ref Reader r, List<string>? files, ReadOnlySpan<byte> lineStrings,
        ReadOnlySpan<byte> strings, ref int budget)
    {
        var formats = new (uint Kind, uint Form)[r.Byte()];
        for (int i = 0; i < formats.Length; ++i) formats[i] = (r.Leb(), r.Leb());
        uint count = r.Leb();
        if (count > 16384) throw new InvalidDataException();
        for (int i = 0; i < count; i++)
        {
            string name = "";
            if (--budget < 0) throw new InvalidDataException();
            foreach ((uint kind, uint form) in formats)
            {
                string text = "";
                switch (form)
                {
                    case 8: text = LineText(ref r); break;
                    case 14: case 31:
                        var str = new Reader((form == 31 ? lineStrings : strings)[checked((int)r.Dword())..]);
                        text = LineText(ref str);
                        break;
                    case 15: r.Leb(); break;
                    case 11: r.Byte(); break;
                    case 5: r.Word(); break;
                    case 6: r.Dword(); break;
                    case 7: r.Take(8); break;
                    case 30: r.Take(16); break;
                    default: throw new InvalidDataException();
                }
                budget -= 1 + text.Length;
                if (budget < 0) throw new InvalidDataException();
                if (kind == 1) name = text;
            }
            files?.Add(name);
        }
    }

    static void ReadProgram(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> lineStrings, ReadOnlySpan<byte> strings,
        List<LyLinkFaultRange> rows, ref int budget)
    {
        if (--budget < 0) return;
        var r = new Reader(bytes);
        uint version = r.Word();
        if (version is < 2 or > 5 || version == 5 && (r.Byte() != 4 || r.Byte() != 0)) return;
        uint headerLength = r.Dword();
        var header = new Reader(r.Take(headerLength));
        uint step = header.Byte();
        if (step == 0 || version >= 4 && header.Byte() != 1) return;
        header.Byte();
        int lineBase = (sbyte)header.Byte();
        uint lineRange = header.Byte(), first = header.Byte();
        if (first == 0 || lineRange == 0) return;
        var counts = header.Take(first - 1);
        var files = new List<string>();
        if (version < 5)
        {
            files.Add("");
            while (LineText(ref header).Length > 0) if (--budget < 0) throw new InvalidDataException();
            while (LineText(ref header) is { Length: > 0 } name)
            {
                if ((budget -= name.Length + 1) < 0 || files.Count >= 16384) throw new InvalidDataException();
                files.Add(name);
                header.Leb(); header.Leb(); header.Leb();
            }
        }
        else
        {
            LineTable(ref header, null, lineStrings, strings, ref budget);
            LineTable(ref header, files, lineStrings, strings, ref budget);
        }
        uint address = 0, file = 1;
        int line = 1;
        LyLinkFaultRange? previous = null;
        while (r.More)
        {
            if (--budget < 0 || rows.Count >= 500_000) throw new InvalidDataException();
            uint op = r.Byte();
            bool end = false;
            checked
            {
                if (op >= first)
                {
                    uint delta = op - first;
                    address += step * (delta / lineRange);
                    line += lineBase + (int)(delta % lineRange);
                }
                else switch (op)
                {
                    case 0:
                        uint length = r.Leb();
                        var ext = new Reader(r.Take(length));
                        switch (ext.Byte())
                        {
                            case 1: end = true; break;
                            case 2: address = ext.Dword(); continue;
                            case 3 when version < 5:
                                if (files.Count >= 16384) throw new InvalidDataException();
                                files.Add(LineText(ref ext));
                                continue;
                            default: continue;
                        }
                        break;
                    case 1: break;
                    case 2: address += step * r.Leb(); continue;
                    case 3: line += SignedLeb(ref r); continue;
                    case 4: file = r.Leb(); continue;
                    case 8: address += step * ((255 - first) / lineRange); continue;
                    case 9: address += r.Word(); continue;
                    default:
                        for (int i = 0; i < counts[(int)op - 1]; i++) r.Leb();
                        continue;
                }
            }
            if (previous is { } prior && address > prior.Start) rows.Add(prior with { End = address });
            if (end)
            {
                address = 0; file = 1; line = 1; previous = null;
            }
            else
            {
                previous = file < files.Count && files[(int)file].Length > 0 && line > 0
                    ? new(address, 0, files[(int)file], line) : null;
            }
        }
    }
}
