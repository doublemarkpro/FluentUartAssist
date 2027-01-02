using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FluentUartAssist.Core;

public sealed record LyLinkJobSerial(uint Address, uint Initial, int Step)
{
    public override string ToString() => $"0x{Address:X8}  ·  起始 {Initial}  ·  步长 {Step}";
}

/// <summary>LYJ1 v3. Carry an opaque, user-supplied LYA2 algorithm through editing. Never load it on the host.</summary>
public sealed record LyLinkJob
{
    const int Header = 144;
    const uint Standard = 0xC09;
    public const int MaxLength = 0x230000;
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly byte[] code;
    readonly uint flags, extra;
    readonly bool reserved;
    public string Name { get; init; }
    public string Algorithm { get; }
    public uint Base => ReadUInt32LittleEndian(code.AsSpan(48));
    public uint Capacity => ReadUInt32LittleEndian(code.AsSpan(52));
    public uint? BoardCapacity { get; init; }
    public uint EffectiveCapacity => BoardCapacity ?? Capacity;
    public FlashBlock[] Regions { get; init; }
    public int RegionCount => Regions.Length;
    public uint RunLimit { get; init; }
    public LyLinkJobSerial? A { get; init; }
    public LyLinkJobSerial? B { get; init; }
    public int PackageBytes => Header + code.Length + Regions.Sum(r => r.Data.Length);
    public string AlgorithmSha256 => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(code));

    // Reuse an operator-approved algorithm without retaining any production inputs, names or counters.
    public LyLinkJob NewProject()
    {
        if (!Editable) throw new InvalidDataException(Mode);
        return new("NewJob", Algorithm, code.ToArray(), Standard, 0, false, []);
    }

    public bool AutoFlash => (flags & 64) != 0;
    public bool Editable => !reserved && (flags & ~0x100u) == Standard && extra <= 1 &&
        A?.Step is null or 0 or 1 && B?.Step is null or 0 or 1;
    public bool CanDeploy => Editable && Problem() == null;
    public string Mode => Editable ? "扇区擦除 · 写后校验 · 软件复位 · 4 MHz" :
        (AutoFlash ? "自动触发 · " : "") + $"未支持的配置 0x{flags:X8}，仅预览";
    public string SerialDescription(bool second)
    {
        var sn = second ? B : A;
        return sn == null ? "关闭" : Editable ? sn.ToString() : $"0x{sn.Address:X8} · 配置未确认";
    }
    public string Summary => string.Join("\n", new[] { $"{Name}  ·  {Algorithm}  ·  {(RunLimit == 0 ? "不限次" : $"限 {RunLimit} 次")}", Mode }
        .Concat(Regions.Select((r, i) => $"{i + 1:D2}    {r}")).Append($"SN A   {SerialDescription(false)}\nSN B   {SerialDescription(true)}"));

    LyLinkJob(string name, string algorithm, byte[] code, uint flags, uint extra, bool reserved, FlashBlock[] regions)
    {
        Name = name; Algorithm = algorithm; this.code = code;
        this.flags = flags; this.extra = extra; this.reserved = reserved; Regions = regions;
    }

    public static LyLinkJob Parse(byte[] bytes)
    {
        uint U(int n) => ReadUInt32LittleEndian(bytes.AsSpan(n));
        int count;
        if (bytes.Length is < Header or > MaxLength || !bytes.AsSpan(0, 4).SequenceEqual("LYJ1"u8) ||
            ReadUInt16LittleEndian(bytes.AsSpan(4)) != 3 || U(8) != bytes.Length ||
            (count = ReadUInt16LittleEndian(bytes.AsSpan(6))) is < 1 or > 4 ||
            U(16) < 56 || U(16) > bytes.Length - Header || !bytes.AsSpan(Header, 4).SequenceEqual("2AYL"u8))
            throw new InvalidDataException("工程格式或长度异常。请使用含 LYA2 算法、1–4 个分区的 LYJ1 v3 工程。");
        if (U(12) != Checksum(bytes)) throw new InvalidDataException("工程 CRC32 不匹配，文件可能不完整。");
        bool reserved = false;
        string Text(int pos, int size)
        {
            var field = bytes.AsSpan(pos, size);
            int n = field.IndexOf((byte)0);
            if (n < 0) n = size;
            if (field[n..].ContainsAnyExcept((byte)0)) reserved = true;
            try { return Utf8.GetString(field[..n]); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("工程文本编码错误。", e); }
        }
        LyLinkJobSerial? Serial(int pos, bool active)
        {
            if (active) return new(U(pos), U(pos + 4), (int)U(pos + 8));
            if (bytes.AsSpan(pos, 12).ContainsAnyExcept((byte)0)) reserved = true;
            return null;
        }
        string algorithm = Text(24, 24), name = Text(48, 32);
        var a = Serial(116, (U(20) & 256) != 0);
        var b = Serial(128, (U(140) & 1) != 0);
        int pos = Header + (int)U(16);
        var regions = new FlashBlock[count];
        for (int i = 0; i < count; i++)
        {
            uint address = U(80 + i * 8), length = U(84 + i * 8);
            if (length == 0 || length > bytes.Length - pos || (ulong)address + length > int.MaxValue)
                throw new InvalidDataException($"分区 {i + 1} 的地址或长度无效。");
            regions[i] = new((int)address, bytes[pos..(pos + (int)length)]);
            pos += (int)length;
        }
        if (pos != bytes.Length) throw new InvalidDataException("存在未声明的分区数据。");
        reserved |= bytes.AsSpan(80 + count * 8, 32 - count * 8).ContainsAnyExcept((byte)0);
        var job = new LyLinkJob(name, algorithm, bytes[Header..(Header + (int)U(16))], U(20), U(140), reserved, regions)
            { RunLimit = U(112), A = a, B = b };
        if (job.Problem() is string problem) throw new InvalidDataException(problem);
        return job;
    }

    public string? Problem()
    {
        if (Algorithm.Length is 0 or > 23 || Algorithm.Any(c => c is < ' ' or > '~') || Capacity == 0 ||
            (ulong)Base + Capacity > int.MaxValue) return "算法标识或 Flash 几何参数无效。";
        if (string.IsNullOrWhiteSpace(Name) || Name.Any(char.IsControl) || Utf8.GetByteCount(Name) > 31)
            return "工程名不能为空或含控制字符，UTF-8 最多 31 字节。";
        if (Regions.Length is < 1 or > 4) return "请添加 1–4 个连续数据分区。";
        if (EffectiveCapacity == 0 || EffectiveCapacity > Capacity)
            return "开发板 Flash 容量应为正数且不超过算法上限。";
        long end = Base, size = Header + code.Length;
        foreach (var r in Regions.OrderBy(r => r.Address))
        {
            if (r.Address < end || r.Data.Length == 0 || (long)r.Address + r.Data.Length > (long)Base + EffectiveCapacity)
                return $"0x{r.Address:X8} 处分区重叠、为空或超出算法地址范围。";
            end = r.End; size += r.Data.Length;
        }
        if (size > MaxLength) return "工程超出支持的大小。";
        // Do not interpret an unknown format as two 32-bit counters. These packages cannot be exported or deployed.
        if (!Editable) return null;
        if (A != null && B?.Address == A.Address) return "两组序列号地址不能相同。";
        foreach (var sn in new[] { A, B })
        {
            if (sn == null) continue;
            if (sn.Address % 4 != 0 || sn.Address < Base || (long)sn.Address + 4 > (long)Base + EffectiveCapacity)
                return "序列号需位于算法范围内并按 4 字节对齐。";
            if (RunLimit > 0 && ((long)sn.Initial + (RunLimit - 1L) * sn.Step) is < 0 or > uint.MaxValue)
                return "序列号在指定次数内会溢出。";
            foreach (var r in Regions)
                for (int i = 0; i < 4; i++)
                    if (sn.Address + i >= r.Address && sn.Address + i < r.End && r.Data[sn.Address + i - r.Address] != 255)
                        return $"0x{sn.Address:X8} 序列号覆盖了非 FF 数据。";
        }
        return null;
    }

    public byte[] Export()
    {
        if (!Editable) throw new InvalidDataException(Mode);
        if (Problem() is string problem) throw new InvalidDataException(problem);
        byte[] bytes = new byte[Header + code.Length + Regions.Sum(r => r.Data.Length)];
        void Put(int pos, uint value) => WriteUInt32LittleEndian(bytes.AsSpan(pos), value);
        "LYJ1"u8.CopyTo(bytes);
        Put(4, 3 | (uint)RegionCount << 16); Put(8, (uint)bytes.Length);
        Put(16, (uint)code.Length); Put(20, Standard | (A == null ? 0u : 256u));
        Utf8.GetBytes(Algorithm, bytes.AsSpan(24)); Utf8.GetBytes(Name, bytes.AsSpan(48));
        code.CopyTo(bytes, Header);
        int pos = Header + code.Length;
        for (int i = 0; i < RegionCount; i++)
        {
            var r = Regions[i];
            Put(80 + i * 8, (uint)r.Address); Put(84 + i * 8, (uint)r.Data.Length);
            r.Data.CopyTo(bytes, pos); pos += r.Data.Length;
        }
        Put(112, RunLimit);
        void Serial(int n, LyLinkJobSerial? sn)
        {
            if (sn == null) return;
            Put(n, sn.Address); Put(n + 4, sn.Initial); Put(n + 8, (uint)sn.Step);
        }
        Serial(116, A); Serial(128, B); Put(140, B == null ? 0u : 1u);
        Put(12, Checksum(bytes));
        return bytes;
    }

    static readonly uint[] Table = Enumerable.Range(0, 256).Select(x =>
    {
        uint word = (uint)x;
        for (int b = 0; b < 8; b++) word = (word >> 1) ^ ((word & 1) == 1 ? 0xEDB88320u : 0);
        return word;
    }).ToArray();

    internal static uint Checksum(byte[] bytes)
    {
        uint crc = uint.MaxValue;
        for (int i = 0; i < bytes.Length; i++)
            crc = Table[(crc ^ (i is >= 12 and < 16 ? 0u : bytes[i])) & 255] ^ (crc >> 8);
        return ~crc;
    }
}
