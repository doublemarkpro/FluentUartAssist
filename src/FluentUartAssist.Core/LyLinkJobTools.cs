using System.Text;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FluentUartAssist.Core;

public sealed record LyLinkSerialPreview(string First, string Last, long? OverflowAt)
{
    public static LyLinkSerialPreview Create(uint start, int step, int bits, bool bigEndian, uint count)
    {
        if (bits is not (8 or 16 or 32) || step is < -2 or > 2 || count == 0)
            throw new InvalidDataException("请选择位宽、步长并填写预计数量。");
        long max = (1L << bits) - 1;
        if (start > max) throw new InvalidDataException("首件数值超过可写范围。");
        long? overflow = step == 0 ? null : (step > 0 ? (max - start) / step : start / -step) + 2L;
        string Bytes(long value)
        {
            if (value < 0 || value > max) return "超出范围";
            Span<byte> data = stackalloc byte[4];
            WriteUInt32LittleEndian(data, (uint)value);
            data = data[..(bits / 8)];
            if (bigEndian) data.Reverse();
            return string.Join(" ", data.ToArray().Select(b => b.ToString("X2")));
        }
        return new(Bytes(start), Bytes(start + (count - 1L) * step), overflow);
    }
}

public sealed record LyLinkFlmInfo(string Name, uint Base, uint Capacity, uint PageSize, string Sha256)
{
    // Only read the public FlashDevice descriptor. Never load or execute the algorithm.
    public static LyLinkFlmInfo Parse(byte[] bytes)
    {
        InvalidDataException Bad() => new("未能验证 ARM FLM 的 FlashDevice 说明。请核对算法文件。");
        ushort U16(int at) => ReadUInt16LittleEndian(bytes.AsSpan(at));
        uint U32(int at) => ReadUInt32LittleEndian(bytes.AsSpan(at));
        if (bytes.Length < 52 || !bytes.AsSpan(0, 7).SequenceEqual("\u007fELF\x01\x01\x01"u8) ||
            U16(18) != 40 || U16(46) != 40 || U16(48) is < 1 or > 4096 ||
            U32(32) + 40L * U16(48) > bytes.Length) throw Bad();
        int Section(uint i) => i < U16(48) ? (int)U32(32) + (int)i * 40 : throw Bad();
        int Data(int s, long offset, int count)
        {
            if (offset < 0 || offset + count > U32(s + 20) || U32(s + 16) + offset + count > bytes.Length) throw Bad();
            return (int)(U32(s + 16) + offset);
        }
        for (uint n = 0; n < U16(48); n++)
        {
            int table = Section(n);
            if (U32(table + 4) != 2 || U32(table + 36) != 16) continue;
            int names = Section(U32(table + 24));
            if (U32(names + 4) != 3 || U32(table + 20) > bytes.Length) throw Bad();
            for (int off = 0; off < U32(table + 20); off += 16)
            {
                int entry = Data(table, off, 16);
                if (U32(entry) + 12L > U32(names + 20) ||
                    !bytes.AsSpan(Data(names, U32(entry), 12), 12).SequenceEqual("FlashDevice\0"u8)) continue;
                int desc = Section(U16(entry + 14));
                if (U32(desc + 4) != 1) throw Bad();
                int pos = Data(desc, U32(entry + 4) - (long)U32(desc + 12), 144);
                string name = Encoding.ASCII.GetString(bytes, pos + 2, 128).Split('\0')[0].Trim();
                uint address = U32(pos + 132), capacity = U32(pos + 136), page = U32(pos + 140);
                if (name.Length == 0 || name.Any(char.IsControl) || page == 0 || page > capacity ||
                    (ulong)address + capacity > 1UL << 32) throw Bad();
                return new(name, address, capacity, page, Convert.ToHexString(SHA256.HashData(bytes)));
            }
        }
        throw Bad();
    }
}

public static class LyLinkJobImage
{
    public static FlashBlock[] Load(string path, string binAddress, LyLinkJob job)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        int limit = checked((int)(job.Base + job.Capacity));
        var blocks = ext switch
        {
            ".uf2" => MatchUf2(FirmwareFile.ReadLimited(path, 8 << 20), job),
            ".bin" => [new FlashBlock(FirmwareFile.ParseAddress(binAddress), FirmwareFile.ReadLimited(path, LyLinkJob.MaxLength))],
            ".hex" or ".ihex" => FirmwareFile.ParseHex(FirmwareFile.ReadLimited(path, 8 << 20), limit),
            _ => LyLinkFlashImage.Load(path, binAddress).Blocks
        };
        var validated = FirmwareFile.Validate(blocks, limit);
        if (validated[0].Address < job.Base) throw new InvalidDataException("文件起点低于芯片可用范围。");
        return validated;
    }

    // Family IDs are from microsoft/uf2 utils/uf2families.json, capacities from LY-Link targets.json.
    public static FlashBlock[] MatchUf2(byte[] bytes, LyLinkJob job)
    {
        var blocks = ParseUf2(bytes, out var family);
        bool match = (family, job.Algorithm, job.Base, job.Capacity) switch
        {
            (0xe48bff56, "RP2040", 0x10000000, 2097152) => true,
            (0xe48bff59, "RP2350", 0x10000000, 4194304) => true,
            (0x5ee21072, "STM32F10x_512", 0x08000000, 524288) => true,
            (0x6d0922fa, "STM32F4xx_512", 0x08000000, 524288) => true,
            _ => false
        };
        if (!match || !job.Editable)
            throw new InvalidDataException("UF2 芯片标识与可编辑工程未能匹配，请使用「检查 FLM / UF2」只读查看。");
        if (blocks.Any(block => block.Address < job.Base || block.End > (long)job.Base + job.EffectiveCapacity))
            throw new InvalidDataException("UF2 的地址范围超过当前设定的实际 Flash 容量。");
        return blocks;
    }

    public static FlashBlock[] ParseUf2(byte[] data, out uint? family)
    {
        family = null;
        if (data.Length is 0 or > 8388608 || data.Length % 512 != 0) throw new InvalidDataException("UF2 块长度不正确。");
        var count = data.Length / 512;
        var seen = new bool[count];
        List<FlashBlock> chunks = [];
        int total = 0;
        for (int p = 0; p < data.Length; p += 512)
        {
            uint Word(int off) => ReadUInt32LittleEndian(data.AsSpan(p + off));
            uint flags = Word(8), addr = Word(12), size = Word(16), index = Word(20);
            if (Word(0) != 0x0A324655 || Word(4) != 0x9E5D5157 || Word(508) != 0x0AB16F30 ||
                flags is not (0 or 0x2000) || index >= count || Word(24) != count || seen[index] ||
                size is < 1 or > 476 || (ulong)addr + size > int.MaxValue)
                throw new InvalidDataException($"UF2 第 {p / 512 + 1} 块格式、序号、地址或扩展选项不受支持。");
            seen[index] = true;
            uint? id = flags == 0 ? null : Word(28);
            if (p != 0 && family != id) throw new InvalidDataException("UF2 存在多种芯片标识。");
            family = id;
            total += (int)size;
            if (total > LyLinkJob.MaxLength) throw new InvalidDataException("UF2 数据超过工程槽容量。");
            chunks.Add(new((int)addr, data.AsSpan(p + 32, (int)size).ToArray()));
        }
        var sorted = FirmwareFile.Validate(chunks, int.MaxValue);
        List<FlashBlock> output = [];
        for (int i = 0; i < sorted.Length; i++)
        {
            int start = sorted[i].Address;
            using var stream = new MemoryStream();
            stream.Write(sorted[i].Data);
            while (i + 1 < sorted.Length && sorted[i + 1].Address == sorted[i].End)
                stream.Write(sorted[++i].Data);
            if (output.Count == 4) throw new InvalidDataException("UF2 含超过四个不连续区域，无法合并空洞。");
            output.Add(new(start, stream.ToArray()));
        }
        return output.ToArray();
    }
}
