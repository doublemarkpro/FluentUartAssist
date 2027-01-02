using System.Text;

namespace FluentUartAssist.Core;

/// <summary>Byte range within one supported device's internal application Flash. End is exclusive.</summary>
public sealed record LyLinkMcuFlashRange
{
    public LyLinkFlashChip Chip { get; }
    public int Address { get; }
    public int Length { get; }
    public int End => Address + Length;

    public LyLinkMcuFlashRange(LyLinkFlashChip chip, int address, int length)
    {
        int limit = LyLinkFlashImage.FlashBase + LyLinkFlashPlan.CapacityOf(chip);
        if (address < LyLinkFlashImage.FlashBase || length < 1 || address > limit - length)
            throw new InvalidDataException($"{chip} 读取范围必须位于 0x{LyLinkFlashImage.FlashBase:X8} – 0x{limit - 1:X8}。");
        Chip = chip;
        Address = address;
        Length = length;
    }

    public static LyLinkMcuFlashRange Entire(LyLinkFlashChip chip) =>
        new(chip, LyLinkFlashImage.FlashBase, LyLinkFlashPlan.CapacityOf(chip));

    public static LyLinkMcuFlashRange Parse(LyLinkFlashChip chip, string first, string last)
    {
        int start, end;
        try { start = FirmwareFile.ParseAddress(first); end = FirmwareFile.ParseAddress(last); }
        catch (InvalidDataException) { throw new InvalidDataException("请输入十六进制起始地址和末地址。"); }
        if (end < start) throw new InvalidDataException("末地址不能小于起始地址。");
        if (end >= Entire(chip).End) throw new InvalidDataException($"末地址不能超过 0x{Entire(chip).End - 1:X8}。");
        return new(chip, start, end - start + 1);
    }

    // Reuse the online programmer's exact boundaries. Keep only the geometry, never a firmware image.
    public static IReadOnlyList<LyLinkFlashSector> Layout(LyLinkFlashChip chip) => chip switch
    {
        LyLinkFlashChip.STM32F103RC => F1.Value,
        LyLinkFlashChip.STM32F407VE => F4.Value,
        _ => throw new InvalidDataException("不支持此目标型号。")
    };

    private static readonly Lazy<IReadOnlyList<LyLinkFlashSector>> F1 = new(() => Units(LyLinkFlashChip.STM32F103RC));
    private static readonly Lazy<IReadOnlyList<LyLinkFlashSector>> F4 = new(() => Units(LyLinkFlashChip.STM32F407VE));

    private static IReadOnlyList<LyLinkFlashSector> Units(LyLinkFlashChip chip)
    {
        var all = Entire(chip);
        var image = new LyLinkFlashImage("", "", [new(all.Address, new byte[all.Length])]);
        return Array.AsReadOnly(image.Plan(chip).Sectors);
    }
}

/// <summary>Snapshot detached from the probe. No operations on this object contact hardware.</summary>
public sealed class LyLinkMcuFlash
{
    private readonly byte[] _data;
    public LyLinkMcuFlashRange Range { get; }
    public string Source { get; }
    public DateTimeOffset CapturedAt { get; } = DateTimeOffset.Now;
    public uint Crc32 { get; }

    internal LyLinkMcuFlash(LyLinkMcuFlashRange range, byte[] data, string source)
    {
        if (data.Length != range.Length) throw new InvalidDataException("读取不完整，未生成快照。");
        Range = range;
        Source = source;
        _data = data;
        // CRC-32/ISO-HDLC over exactly the requested bytes, excluding SWD alignment padding.
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
        }
        Crc32 = ~crc;
    }

    public byte this[int address] => address >= Range.Address && address < Range.End
        ? _data[address - Range.Address] : throw new ArgumentOutOfRangeException(nameof(address));

    public byte[] ToBin() => _data.ToArray();

    public string ToHex() => MspImage.ToHex([new(Range.Address, _data)], LyLinkMcuFlashRange.Entire(Range.Chip).End);

    public async Task SaveAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("请选择完整的备份路径。");
        token.ThrowIfCancellationRequested();
        byte[] bytes = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".bin" => _data,
            ".hex" => await Task.Run(() => Encoding.ASCII.GetBytes(ToHex()), token).ConfigureAwait(false),
            _ => throw new InvalidDataException("备份文件须为 .bin 或 .hex。")
        };
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public LyLinkMcuFlashComparison Compare(LyLinkFlashImage reference) => new(this, reference.Plan(Range.Chip));
}

public sealed record LyLinkMcuFlashUnit(LyLinkFlashSector Sector, int Compared, int Different, int? First);

/// <summary>Only bytes present in both the file and snapshot participate. Sparse holes are unknown.</summary>
public sealed class LyLinkMcuFlashComparison
{
    private readonly LyLinkMcuFlash _snapshot;
    private readonly byte?[] _reference;
    public string Name { get; }
    public string Digest { get; }
    public int Compared { get; }
    public int Different { get; }
    public int Outside { get; }
    public int? First { get; }
    public IReadOnlyList<LyLinkMcuFlashUnit> Units { get; }
    readonly FlashBlock[] segments;
    public string SegmentsAt(int start, int end) => string.Join("、", segments
        .Select((block, i) => (block, i)).Where(x => x.block.Address < end && x.block.End > start)
        .Select(x => $"{Name} · 加载段 {x.i + 1}").Take(4));
    public bool ImageMatches => Outside == 0 && Different == 0;

    internal LyLinkMcuFlashComparison(LyLinkMcuFlash snapshot, LyLinkFlashPlan plan)
    {
        _snapshot = snapshot;
        var range = snapshot.Range;
        _reference = new byte?[range.Length];
        Name = plan.Image.Name;
        Digest = plan.Image.Digest;
        var units = new List<LyLinkMcuFlashUnit>();
        int i = 0;
        var blocks = segments = plan.Image.Blocks;
        foreach (var sector in plan.Sectors)
        {
            int compared = 0, different = 0;
            int? first = null;
            while (i < blocks.Length && blocks[i].Address < sector.End)
            {
                var block = blocks[i];
                int start = Math.Max(Math.Max(sector.Address, range.Address), block.Address);
                int end = Math.Min(Math.Min(sector.End, range.End), block.End);
                for (int address = start; address < end; address++)
                {
                    byte value = block.Data[address - block.Address];
                    _reference[address - range.Address] = value;
                    compared++;
                    if (snapshot[address] == value) continue;
                    first ??= address;
                    different++;
                }
                if (block.End > sector.End) break;
                i++;
            }
            if (compared == 0) continue;
            units.Add(new(sector, compared, different, first));
            First ??= first;
            Compared += compared;
            Different += different;
        }
        if (Compared == 0) throw new InvalidDataException("文件与快照没有共同地址。请核对 BIN 基址或扩大读取范围。");
        Units = units.AsReadOnly();
        Outside = plan.DataBytes - Compared;
    }

    public byte? Expected(int address) => address >= _snapshot.Range.Address && address < _snapshot.Range.End
        ? _reference[address - _snapshot.Range.Address] : null;

    public int? NextDifference(int address, bool backwards)
    {
        var range = _snapshot.Range;
        if (address < range.Address || address >= range.End) throw new ArgumentOutOfRangeException(nameof(address));
        int step = backwards ? -1 : 1;
        for (int a = address + step; a >= range.Address && a < range.End; a += step)
            if (Expected(a) is byte value && value != _snapshot[a]) return a;
        return null;
    }
}
