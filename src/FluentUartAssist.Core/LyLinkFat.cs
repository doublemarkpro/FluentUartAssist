using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FluentUartAssist.Core;

/// <summary>A directory entry belongs to exactly one validated, immutable image.</summary>
public sealed class LyLinkFatEntry
{
    public string Name { get; }
    public bool IsDirectory { get; }
    public int Length { get; }
    public DateTime? Modified { get; }
    public int FirstCluster => Chain.Length == 0 ? 0 : Chain[0];
    public IReadOnlyList<LyLinkFatEntry> Children { get; internal set; } = [];
    internal object Owner { get; }
    internal int[] Chain { get; }

    internal LyLinkFatEntry(object owner, string name, bool directory, int length, DateTime? modified, int[] chain)
    {
        Owner = owner;
        Name = name;
        IsDirectory = directory;
        Length = length;
        Modified = modified;
        Chain = chain;
    }
}

/// <summary>Offline FAT reader. No mounting, repair, path extraction or access to the source after opening.</summary>
public sealed partial class LyLinkFatImage
{
    public const int MaxBytes = 64 * 1024 * 1024;
    public const int MaxEntries = 20000;
    public int ImageBytes => data.Length;
    public int Offset { get; }
    public int VolumeBytes { get; }
    public int FatBits { get; }
    public int ClusterBytes { get; }
    public int Capacity => clusters * ClusterBytes;
    public int FreeBytes { get; }
    public int BadBytes { get; }
    public int UsedBytes => Capacity - FreeBytes - BadBytes;
    public int UnreferencedBytes { get; }
    public int FileBytes { get; private set; }
    public int FileCount { get; private set; }
    public int FolderCount { get; private set; }
    public int InvalidLongNames { get; private set; }
    public LyLinkFatEntry Root { get; }

    readonly object owner = new();
    readonly byte[] data;
    readonly int fatStart, dataStart, clusters, reserved;
    readonly bool[] claimed;
    static readonly Encoding ShortEncoding = CodePagesEncodingProvider.Instance.GetEncoding(437) ?? Encoding.ASCII;

    public static LyLinkFatImage Open(string path, int? offset = null) =>
        new(FirmwareFile.ReadLimited(path, MaxBytes), offset);

    public static LyLinkFatImage Parse(byte[] image, int? offset = null)
    {
        if (image.Length > MaxBytes) throw new InvalidDataException("镜像超过 64 MiB。");
        return new((byte[])image.Clone(), offset);
    }

    int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at, 2));
    uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at, 4));

    (int offset, int limit) Locate(int? offset)
    {
        if (data.Length < 512 || offset < 0 || offset > data.Length - 512)
            throw new InvalidDataException("镜像或偏移处不足一个引导扇区。");
        int start = offset ?? 0;
        if (offset == 0 || (data[0] is 0xEB or 0xE9 && U16(11) is 512 or 1024 or 2048 or 4096))
            return (start, data.Length - start);
        if (U16(510) != 0xAA55)
        {
            if (offset != null) return (start, data.Length - start);
            throw new InvalidDataException("未找到 FAT 引导扇区，请核对镜像和字节偏移。");
        }
        List<(int Start, int Length)> volumes = [];
        for (int p = 446; p < 510; p += 16)
        {
            if (data[p + 4] is not (1 or 4 or 6 or 0x0B or 0x0C or 0x0E)) continue;
            long from = U32(p + 8) * 512L, length = U32(p + 12) * 512L;
            if (data[p] is not (0 or 128) || from < 512 || length < 512 || from + length > data.Length)
                throw new InvalidDataException("MBR 中的 FAT 分区越界或无效。");
            if (volumes.Any(v => from < v.Start + v.Length && v.Start < from + length))
                throw new InvalidDataException("MBR 中的 FAT 分区相互重叠。");
            volumes.Add(((int)from, (int)length));
        }
        if (offset != null)
        {
            foreach (var volume in volumes)
                if (volume.Start == start) return volume;
            if (volumes.Count > 0) throw new InvalidDataException("指定偏移不是 FAT 主分区起点。");
            return (start, data.Length - start);
        }
        if (volumes.Count == 0) throw new InvalidDataException("没有识别到 FAT12、FAT16 或 FAT32 卷，请指定字节偏移。");
        if (volumes.Count > 1) throw new InvalidDataException("多个 FAT 主分区，请指定字节偏移后重开 " +
            string.Join("、", volumes.Select(v => $"0x{v.Start:X}")) + "。");
        return volumes[0];
    }

    LyLinkFatImage(byte[] bytes, int? offset)
    {
        data = bytes;
        (Offset, int limit) = Locate(offset);
        if (U16(Offset + 510) != 0xAA55 || data[Offset] is not (0xEB or 0xE9))
            throw new InvalidDataException("引导扇区标记不正确。");
        int sector = U16(Offset + 11), perCluster = data[Offset + 13], boot = U16(Offset + 14);
        int copies = data[Offset + 16], rootEntries = U16(Offset + 17);
        int smallTotal = U16(Offset + 19), smallFat = U16(Offset + 22);
        long total = smallTotal == 0 ? U32(Offset + 32) : smallTotal;
        long fat = smallFat == 0 ? U32(Offset + 36) : smallFat;
        if (sector is not (512 or 1024 or 2048 or 4096) || perCluster is 0 or > 128 ||
            (perCluster & (perCluster - 1)) != 0 || boot == 0 || copies is not (1 or 2) ||
            total * sector > limit || fat == 0)
            throw new InvalidDataException("FAT 扇区、簇大小或声明长度无效，镜像可能已截断。");
        int rootSectors = (rootEntries * 32 + sector - 1) / sector;
        long first = boot + fat * copies + rootSectors;
        if (first + perCluster > total) throw new InvalidDataException("卷内没有完整数据簇。");
        VolumeBytes = (int)(total * sector);
        ClusterBytes = sector * perCluster;
        clusters = (int)((total - first) / perCluster);
        FatBits = clusters < 4085 ? 12 : clusters < 65525 ? 16 : 32;
        reserved = FatBits switch { 12 => 0xFF0, 16 => 0xFFF0, _ => 0xFFFFFF0 };
        int fatBytes = (int)(fat * sector);
        if ((clusters + 2L) * FatBits > fatBytes * 8L ||
            (FatBits == 32 ? rootEntries != 0 || smallFat != 0 || U16(Offset + 42) != 0 : rootEntries == 0 || smallFat == 0))
            throw new InvalidDataException("簇数量、根目录和 FAT 表结构不一致。");
        int flags = FatBits == 32 ? U16(Offset + 40) : 0;
        bool mirrored = (flags & 0x80) == 0;
        int active = mirrored ? 0 : flags & 15;
        if (active >= copies) throw new InvalidDataException("活动 FAT 表不存在。");
        fatStart = Offset + boot * sector + active * fatBytes;
        if (copies == 2 && mirrored && !data.AsSpan(fatStart, fatBytes).SequenceEqual(data.AsSpan(fatStart + fatBytes, fatBytes)))
            throw new InvalidDataException("两份 FAT 表不一致，已停止解析。请重新备份。");
        if ((data[Offset + 21] != 0xF0 && data[Offset + 21] < 0xF8) ||
            (Fat(0) & 0xFF) != data[Offset + 21] || Fat(0) < reserved || Fat(1) == 0)
            throw new InvalidDataException("FAT 表首部与引导扇区不符。");
        dataStart = Offset + (int)first * sector;
        claimed = new bool[clusters + 2];
        Root = new(owner, "/", true, 0, null, FatBits == 32 ? Chain((int)(U32(Offset + 44) & 0xFFFFFFF), null) : []);
        ReadDirectory(Root, 0, dataStart - rootSectors * sector, rootEntries);
        for (int i = 2; i < claimed.Length; i++)
        {
            int value = Fat(i);
            if (value == 0) FreeBytes += ClusterBytes;
            else if (value == reserved + 7) BadBytes += ClusterBytes;
            else if (!claimed[i]) UnreferencedBytes += ClusterBytes;
        }
    }

    int Fat(int index) => FatBits switch
    {
        12 => (U16(fatStart + index + index / 2) >> (index % 2 * 4)) & 0xFFF,
        16 => U16(fatStart + index * 2),
        _ => (int)(U32(fatStart + index * 4) & 0xFFFFFFF)
    };

    int[] Chain(int index, int? length)
    {
        if (length == 0 && index == 0) return [];
        List<int> chain = [];
        while (true)
        {
            if (index < 2 || index >= claimed.Length || index >= reserved)
                throw new InvalidDataException("文件或目录指向空闲簇、坏簇、保留簇或卷外地址。");
            if (claimed[index]) throw new InvalidDataException("发现循环或交叉占用的簇链。");
            claimed[index] = true;
            chain.Add(index);
            index = Fat(index);
            if (index >= reserved + 8) break;
        }
        if (length is int bytes && chain.Count != (bytes + ClusterBytes - 1) / ClusterBytes)
            throw new InvalidDataException("文件长度与簇链不匹配。");
        return chain.ToArray();
    }

    int At(int cluster) => dataStart + (cluster - 2) * ClusterBytes;

    void CheckFile(LyLinkFatEntry file)
    {
        if (file.Owner != owner || file.IsDirectory) throw new ArgumentException("请选择本卷中的文件。", nameof(file));
    }

    IEnumerable<ReadOnlyMemory<byte>> Payload(LyLinkFatEntry file, int limit = int.MaxValue)
    {
        int remaining = Math.Min(file.Length, limit);
        foreach (int id in file.Chain)
        {
            if (remaining == 0) yield break;
            int length = Math.Min(remaining, ClusterBytes);
            yield return data.AsMemory(At(id), length);
            remaining -= length;
        }
    }

    public byte[] ReadFile(LyLinkFatEntry file, int maxBytes = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        CheckFile(file);
        byte[] output = new byte[Math.Min(maxBytes, file.Length)];
        int position = 0;
        foreach (var chunk in Payload(file, maxBytes))
        {
            chunk.Span.CopyTo(output.AsSpan(position));
            position += chunk.Length;
        }
        return output;
    }

    public string FileSha256(LyLinkFatEntry file)
    {
        CheckFile(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var chunk in Payload(file)) hash.AppendData(chunk.Span);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public void ExportNew(LyLinkFatEntry file, string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path).Contains(':'))
            throw new IOException("请选择新文件的完整路径。");
        CheckFile(file);
        using var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
        foreach (var chunk in Payload(file)) target.Write(chunk.Span);
        target.Flush(true);
        if (target.Length != file.Length) throw new IOException("导出文件长度不一致。");
        target.Position = 0;
        byte[] block = new byte[ClusterBytes];
        foreach (var chunk in Payload(file))
        {
            Span<byte> part = block.AsSpan(0, chunk.Length);
            target.ReadExactly(part);
            if (!part.SequenceEqual(chunk.Span)) throw new IOException("导出文件回读不一致。");
        }
    }

    static bool ValidName(string name) => name.Length is > 0 and <= 255 && name[^1] is not (' ' or '.') &&
        !name.Any(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\uFFFF' ||
            char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    string ShortName(int at)
    {
        string stem = ShortEncoding.GetString(data, at, 8).TrimEnd(' ');
        string suffix = ShortEncoding.GetString(data, at + 8, 3).TrimEnd(' ');
        if (data[at] == 5) stem = ShortEncoding.GetString([0xE5]) + stem[1..];
        if ((data[at + 12] & 8) != 0) stem = stem.ToLowerInvariant();
        if ((data[at + 12] & 16) != 0) suffix = suffix.ToLowerInvariant();
        return suffix.Length > 0 ? stem + "." + suffix : stem;
    }

    static readonly int[] LongPositions = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];

    string? LongName(List<int> entries, int shortAt)
    {
        int checksum = 0;
        for (int i = 0; i < 11; i++)
            checksum = (((checksum >> 1) | ((checksum & 1) << 7)) + data[shortAt + i]) & 255;
        if (entries.Count > 20) return null;
        Span<char> buffer = stackalloc char[260];
        int count = 0;
        bool ended = false;
        for (int i = 1; i <= entries.Count; i++)
        {
            int at = entries[^i];
            if (data[at] != (i == entries.Count ? 64 + i : i) || data[at + 13] != checksum ||
                data[at + 12] != 0 || U16(at + 26) != 0) return null;
            foreach (int pos in LongPositions)
            {
                char c = (char)U16(at + pos);
                if (ended && c != '\uFFFF') return null;
                if (c == '\0') ended = true;
                else if (!ended) buffer[count++] = c;
            }
        }
        string name = new(buffer[..count]);
        for (int i = 0; i < count; i++)
        {
            if (!char.IsSurrogate(buffer[i])) continue;
            if (i + 1 == count || !char.IsSurrogatePair(buffer[i], buffer[i + 1])) return null;
            i++;
        }
        return ValidName(name) ? name : null;
    }

    DateTime? Modified(int at)
    {
        int date = U16(at + 24), time = U16(at + 22);
        if (date == 0) return null;
        try { return new(1980 + (date >> 9), (date >> 5) & 15, date & 31, time >> 11, (time >> 5) & 63, (time & 31) * 2); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    void ReadDirectory(LyLinkFatEntry parent, int depth, int fixedStart = 0, int rootCount = 0)
    {
        if (depth > 32) throw new InvalidDataException("目录嵌套超过 32 层。");
        var children = new List<LyLinkFatEntry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var longEntries = new List<int>();
        int count = rootCount > 0 ? rootCount : parent.Chain.Length * (ClusterBytes / 32);
        for (int i = 0; i < count; i++)
        {
            int at = rootCount > 0 ? fixedStart + i * 32 : At(parent.Chain[i * 32 / ClusterBytes]) + i * 32 % ClusterBytes;
            if (data[at] == 0) break;
            int attributes = data[at + 11];
            if (data[at] == 0xE5) { longEntries.Clear(); continue; }
            if (attributes == 0x0F)
            {
                if (longEntries.Count < 21) longEntries.Add(at);
                continue;
            }
            bool folder = (attributes & 16) != 0;
            if ((attributes & 8) != 0) { longEntries.Clear(); continue; }
            string alias = ShortName(at);
            string name = alias;
            if (longEntries.Count > 0)
            {
                string? full = LongName(longEntries, at);
                if (full == null) InvalidLongNames++;
                else name = full;
                longEntries.Clear();
            }
            if (folder && alias is "." or "..") continue;
            if (!ValidName(alias) || !ValidName(name) || !names.Add(name) ||
                (!name.Equals(alias, StringComparison.OrdinalIgnoreCase) && !names.Add(alias)))
                throw new InvalidDataException("目录中存在无效或重名条目。");
            if (FileCount + FolderCount >= MaxEntries) throw new InvalidDataException("文件和目录合计超过 20,000 项。");
            uint length = U32(at + 28);
            if (length > Capacity || (folder && length != 0)) throw new InvalidDataException("文件或目录长度无效。");
            int start = U16(at + 26);
            if (FatBits == 32) start |= (U16(at + 20) & 0xFFF) << 16;
            var item = new LyLinkFatEntry(owner, name, folder, (int)length, Modified(at), Chain(start, folder ? null : (int)length));
            children.Add(item);
            if (folder) { FolderCount++; ReadDirectory(item, depth + 1); }
            else { FileCount++; FileBytes += item.Length; }
        }
        parent.Children = children.OrderBy(f => !f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
    }
}
