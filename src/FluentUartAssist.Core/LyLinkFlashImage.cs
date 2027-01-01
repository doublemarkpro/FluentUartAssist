using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkFlashChip { STM32F103RC, STM32F407VE }

public sealed record LyLinkFlashSector(int Index, int Address, int Size)
{
    public int End => checked(Address + Size);
}

public sealed record LyLinkFlashPlan(LyLinkFlashChip Chip, LyLinkFlashImage Image, LyLinkFlashSector[] Sectors)
{
    public int Capacity => CapacityOf(Chip);
    public int DataBytes => Image.Blocks.Sum(b => b.Data.Length);
    public int EraseBytes => Sectors.Sum(s => s.Size);

    public static int CapacityOf(LyLinkFlashChip chip) => chip switch
    {
        LyLinkFlashChip.STM32F103RC => 256 * 1024,
        LyLinkFlashChip.STM32F407VE => 512 * 1024,
        _ => throw new InvalidDataException("不支持此目标型号。")
    };
}

/// <summary>File-backed bytes only. Gaps between blocks never authorize erasing their contents.</summary>
public sealed record LyLinkFlashImage(string Name, string Digest, FlashBlock[] Blocks)
{
    public const int FlashBase = 0x08000000;
    private const int MaxImage = 512 * 1024, MaxBlocks = 4096;

    private static int Limit(string extension) => extension switch
    {
        ".bin" => MaxImage,
        ".hex" or ".ihex" => 8 * 1024 * 1024,
        ".elf" or ".axf" => 64 * 1024 * 1024,
        _ => throw new InvalidDataException("请选择 BIN、Intel HEX 或 ARM ELF / AXF 文件。")
    };

    public static LyLinkFlashImage Load(string path, string binAddress)
    {
        // ReadLimited reports its cap in whole MiB. Enforce the smaller raw BIN cap in Parse.
        int limit = Limit(Path.GetExtension(path).ToLowerInvariant());
        var bytes = FirmwareFile.ReadLimited(path, Math.Max(1024 * 1024, limit));
        return Parse(Path.GetFileName(path), bytes, binAddress);
    }

    public static LyLinkFlashImage Parse(string name, byte[] contents, string binAddress)
    {
        ArgumentNullException.ThrowIfNull(contents);
        string extension = Path.GetExtension(name).ToLowerInvariant();
        int max = Limit(extension);
        if (contents.Length == 0 || contents.Length > max)
            throw new InvalidDataException($"文件为空或超过 {max / 1024:N0} KiB。");
        FlashBlock[] blocks = extension switch
        {
            ".bin" => [new(FirmwareFile.ParseAddress(binAddress), contents.ToArray())],
            ".hex" or ".ihex" => Hex(contents),
            _ => Elf(contents)
        };
        return new(Path.GetFileName(name), Convert.ToHexString(SHA256.HashData(contents)), Validate(blocks, MaxImage));
    }

    private static FlashBlock[] Hex(byte[] data)
    {
        // Bound record count before the shared parser allocates and sorts individual records.
        ReadOnlySpan<byte> input = data;
        if (input.StartsWith(Encoding.UTF8.Preamble)) input = input[Encoding.UTF8.Preamble.Length..];
        int records = 0, width = 0;
        foreach (byte b in input)
        {
            if (b is 10 or 13) { width = 0; continue; }
            if (b == ':') records++;
            if (++width > 524 || b > 126 || b < 32 && b != 9 || records > 131072)
                throw new InvalidDataException("Intel HEX 存在无效字符、行过长或记录过多。");
        }
        return FirmwareFile.ParseHex(data, FlashBase + MaxImage);
    }

    private static FlashBlock[] Elf(byte[] data)
    {
        // Unlike symbol lookup, flashing must account for every file-backed PT_LOAD.
        // Section headers and debug information are optional and never supply write addresses.
        ushort U16(int p) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
        uint U32(int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
        if (data.Length < 52 || !data.AsSpan(0, 7).SequenceEqual("\u007fELF\x01\x01\x01"u8) ||
            U16(16) != 2 || U16(18) != 40 || U32(20) != 1 || U16(40) != 52)
            throw new InvalidDataException("需要 32 位小端 ARM ELF 可执行文件。");

        uint table = U32(28);
        int count = U16(44);
        if (U16(42) != 32 || count is < 1 or > 1024 || table < 52 || (ulong)table + 32u * (uint)count > (ulong)data.Length)
            throw new InvalidDataException("ELF 程序头缺失、过多或超出文件。");

        var parts = new List<FlashBlock>();
        ulong total = 0;
        for (int i = 0, p = (int)table; i < count; i++, p += 32)
        {
            if (U32(p) != 1) continue;
            uint offset = U32(p + 4), run = U32(p + 8), load = U32(p + 12);
            uint size = U32(p + 16), memory = U32(p + 20);
            if (size > memory || (ulong)run + memory > 1UL << 32 || size > 0 && (ulong)offset + size > (ulong)data.Length)
                throw new InvalidDataException($"ELF 加载段 {i} 的文件范围或运行地址无效。");
            if (size == 0) continue; // .bss has no initializers to program.
            if (load < FlashBase || (ulong)load + size > FlashBase + MaxImage || (total += size) > MaxImage)
                throw new InvalidDataException($"ELF 加载段 {i} 的物理地址 0x{load:X8} 或长度超出片内 Flash。");
            parts.Add(new((int)load, data.AsSpan((int)offset, (int)size).ToArray()));
        }
        return parts.ToArray();
    }

    private static FlashBlock[] Validate(FlashBlock[] blocks, int capacity)
    {
        if (blocks.Length > MaxBlocks) throw new InvalidDataException($"固件数据过于分散，最多支持 {MaxBlocks} 个片段。");
        var sorted = FirmwareFile.Validate(blocks, FlashBase + capacity);
        if (sorted[0].Address < FlashBase)
            throw new InvalidDataException($"地址 0x{sorted[0].Address:X8} 低于片内 Flash 起始地址 0x{FlashBase:X8}。");
        return sorted;
    }

    public LyLinkFlashPlan Plan(LyLinkFlashChip chip)
    {
        int capacity = LyLinkFlashPlan.CapacityOf(chip);
        var blocks = Validate(Blocks, capacity);
        var sectors = new List<LyLinkFlashSector>();
        int address = FlashBase, block = 0;
        for (int i = 0; address < FlashBase + capacity && block < blocks.Length; i++)
        {
            int size = chip == LyLinkFlashChip.STM32F103RC ? 2048 :
                i < 4 ? 16 * 1024 : i == 4 ? 64 * 1024 : 128 * 1024;
            int end = address + size;
            if (blocks[block].Address < end) sectors.Add(new(i, address, size));
            while (block < blocks.Length && blocks[block].End <= end) block++;
            address = end;
        }
        var snapshot = this with { Blocks = blocks.Select(b => new FlashBlock(b.Address, b.Data.ToArray())).ToArray() };
        return new(chip, snapshot, sectors.ToArray());
    }
}
