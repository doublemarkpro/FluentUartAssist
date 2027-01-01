using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkFlashChip { STM32F103RC, STM32F407VE }

public sealed record LyLinkFlashSector(int Index, int Address, int Size)
{
    public int End => checked(Address + Size);
}

/// <summary>Adjacent erase units touched by the image. End is exclusive.</summary>
public sealed record LyLinkFlashRange(int FirstIndex, int LastIndex, int Address, int End, int DataBytes)
{
    public int Size => End - Address;
    public int PreserveBytes => Size - DataBytes;
}

public sealed record LyLinkFlashPlan(LyLinkFlashChip Chip, LyLinkFlashImage Image, LyLinkFlashSector[] Sectors)
{
    public int Capacity => CapacityOf(Chip);
    public int DataBytes => Image.Blocks.Sum(b => b.Data.Length);
    public int EraseBytes => Sectors.Sum(s => s.Size);
    public int PreserveBytes => EraseBytes - DataBytes;

    public LyLinkFlashRange[] Ranges
    {
        get
        {
            var ranges = new List<LyLinkFlashRange>();
            int block = 0;
            for (int i = 0; i < Sectors.Length; i++)
            {
                var first = Sectors[i];
                while (i + 1 < Sectors.Length && Sectors[i].End == Sectors[i + 1].Address) i++;
                var last = Sectors[i];
                // Every block is wholly contained in one contiguous range, even across sector boundaries.
                int bytes = 0;
                while (block < Image.Blocks.Length && Image.Blocks[block].Address < last.End)
                    bytes += Image.Blocks[block++].Data.Length;
                ranges.Add(new(first.Index, last.Index, first.Address, last.End, bytes));
            }
            return ranges.ToArray();
        }
    }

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
    public const int MaxFiles = 16;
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

    public LyLinkFlashImage WithBinAddress(string address)
    {
        if (!Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || Blocks.Length != 1)
            throw new InvalidDataException("仅 BIN 文件可单独设置写入地址。");
        var block = new FlashBlock(FirmwareFile.ParseAddress(address), Blocks[0].Data);
        Validate([block], MaxImage);
        return this with { Blocks = [new(block.Address, block.Data.ToArray())] };
    }

    private static FlashBlock[] Validate(FlashBlock[] blocks, int capacity, int previous = 0)
    {
        if (blocks.Length > MaxBlocks - previous) throw new InvalidDataException($"固件数据过于分散，最多支持 {MaxBlocks} 个片段。");
        if (blocks.Any(b => b?.Data == null)) throw new InvalidDataException("固件数据段缺失。");
        var sorted = FirmwareFile.Validate(blocks, FlashBase + capacity);
        if (sorted[0].Address < FlashBase)
            throw new InvalidDataException($"地址 0x{sorted[0].Address:X8} 低于片内 Flash 起始地址 0x{FlashBase:X8}。");
        return sorted;
    }

    /// <summary>Validate the selection as one operation. The snapshot never fills sparse gaps.</summary>
    public static LyLinkFlashPlan Plan(LyLinkFlashChip chip, IReadOnlyList<LyLinkFlashImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count is < 1 or > MaxFiles)
            throw new InvalidDataException($"请选择 1 至 {MaxFiles} 个固件文件。");
        if (images.Any(image => image?.Blocks == null)) throw new InvalidDataException("固件文件缺失。");
        if (images.Count == 1) return images[0].Plan(chip);

        int capacity = LyLinkFlashPlan.CapacityOf(chip);
        var parts = new List<(FlashBlock Block, int File)>();
        string Label(int i) => $"#{i + 1} {images[i].Name}";
        for (int i = 0; i < images.Count; i++)
        {
            try
            {
                foreach (var block in Validate(images[i].Blocks, capacity, parts.Count))
                    parts.Add((block, i));
            }
            catch (InvalidDataException ex) { throw new InvalidDataException($"{Label(i)} · {ex.Message}", ex); }
        }
        parts.Sort((a, b) => a.Block.Address.CompareTo(b.Block.Address));
        for (int i = 1; i < parts.Count; i++)
        {
            var left = parts[i - 1];
            var right = parts[i];
            if (right.Block.Address < left.Block.End)
                throw new InvalidDataException($"{Label(left.File)} 与 {Label(right.File)} 在 0x{right.Block.Address:X8} 重叠。");
        }

        // Bind the multi-file digest to the exact bytes and placement, independent of file picker order.
        var blocks = parts.Select(p => new FlashBlock(p.Block.Address, p.Block.Data.ToArray())).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        foreach (var block in blocks)
        {
            BinaryPrimitives.WriteInt32LittleEndian(header, block.Address);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], block.Data.Length);
            hash.AppendData(header);
            hash.AppendData(block.Data);
        }
        var snapshot = new LyLinkFlashImage($"{images.Count} 个固件", Convert.ToHexString(hash.GetHashAndReset()), blocks);
        return snapshot.BuildPlan(chip, capacity);
    }

    public LyLinkFlashPlan Plan(LyLinkFlashChip chip)
    {
        int capacity = LyLinkFlashPlan.CapacityOf(chip);
        var blocks = Validate(Blocks, capacity);
        var snapshot = this with { Blocks = blocks.Select(b => new FlashBlock(b.Address, b.Data.ToArray())).ToArray() };
        return snapshot.BuildPlan(chip, capacity);
    }

    private LyLinkFlashPlan BuildPlan(LyLinkFlashChip chip, int capacity)
    {
        var sectors = new List<LyLinkFlashSector>();
        int address = FlashBase, block = 0;
        for (int i = 0; address < FlashBase + capacity && block < Blocks.Length; i++)
        {
            int size = chip == LyLinkFlashChip.STM32F103RC ? 2048 :
                i < 4 ? 16 * 1024 : i == 4 ? 64 * 1024 : 128 * 1024;
            int end = address + size;
            if (Blocks[block].Address < end) sectors.Add(new(i, address, size));
            while (block < Blocks.Length && Blocks[block].End <= end) block++;
            address = end;
        }
        return new(chip, this, sectors.ToArray());
    }
}
