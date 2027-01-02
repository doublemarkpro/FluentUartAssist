using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkMemoryType { Hex, UInt8, Int8, UInt16, Int16, UInt32, Int32, Float32, Text }

public sealed class LyLinkMemoryEdit
{
    internal LyLinkMemoryEdit(LyLinkMemory owner, uint address, byte[] next)
    {
        Owner = owner;
        Address = address;
        Bytes = next;
    }

    internal LyLinkMemory Owner { get; }
    internal byte[] Bytes { get; }
    public uint Address { get; }
    public int Width => Bytes.Length;
    public string Before => Packet.FormatHex(Owner.Read(Address, Width));
    public string After => Packet.FormatHex(Bytes);
}

/// <summary>Immutable little-endian SRAM snapshot. Edits always refer to the source snapshot and its board.</summary>
public sealed class LyLinkMemory
{
    private readonly byte[] data;
    internal string Identity { get; }
    public uint Start => Target.RamStart;
    public uint End => Start + (uint)data.Length;
    public int Length => data.Length;
    public LyLinkTargetInfo Target { get; }
    public string Serial { get; }
    public bool Simulated { get; }
    public DateTimeOffset Time { get; }
    private readonly Dictionary<uint, DateTimeOffset> refreshed = [];

    public DateTimeOffset ReadAt(uint address)
    {
        if (!Target.ContainsRam(address, 1)) throw new ArgumentOutOfRangeException(nameof(address));
        return refreshed.GetValueOrDefault(address, Time);
    }

    public bool SameDevice(LyLinkMemory other) => Simulated == other.Simulated && Serial == other.Serial &&
        Identity == other.Identity && Target.CpuId == other.Target.CpuId && Target.DpId == other.Target.DpId;

    public uint[] Differences(LyLinkMemory baseline)
    {
        if (!SameDevice(baseline)) throw new InvalidOperationException("开发板不同，请重新设置对比基准。");
        uint first = Math.Max(Start, baseline.Start), end = Math.Min(End, baseline.End);
        if (first >= end) throw new ArgumentException("两次读取没有共同的地址。");
        List<uint> changed = [];
        for (uint at = first; at < end; at++)
            if (this[at] != baseline[at]) changed.Add(at);
        return changed.ToArray();
    }

    internal LyLinkMemory(LyLinkTargetInfo target, string serial, string identity, byte[] bytes,
        bool simulated = false, DateTimeOffset? time = null)
    {
        if (bytes.Length != target.RamSize || !target.ContainsRam(target.RamStart, bytes.Length))
            throw new ArgumentException("快照长度与目标声明的 SRAM 不一致。");
        Target = target;
        Serial = serial;
        Identity = identity;
        data = bytes;
        Simulated = simulated;
        Time = time ?? DateTimeOffset.Now;
    }

    public byte[] Read(uint address, int width)
    {
        if (!Target.ContainsRam(address, width)) throw new ArgumentException("地址或数据长度超出当前 SRAM 快照。");
        return data.AsSpan((int)(address - Start), width).ToArray();
    }

    public byte this[uint address] => address >= Start && address < End ? data[address - Start] :
        throw new ArgumentOutOfRangeException(nameof(address));

    public static int Width(LyLinkMemoryType kind) => kind switch
    {
        LyLinkMemoryType.UInt8 or LyLinkMemoryType.Int8 => 1,
        LyLinkMemoryType.UInt16 or LyLinkMemoryType.Int16 => 2,
        LyLinkMemoryType.UInt32 or LyLinkMemoryType.Int32 or LyLinkMemoryType.Float32 => 4,
        _ => 0
    };

    public string Format(uint address, LyLinkMemoryType kind)
    {
        int size = Width(kind);
        if (size == 0 || !Target.ContainsRam(address, size)) return "—";
        var b = data.AsSpan((int)(address - Start), size);
        IFormattable value = kind switch
        {
            LyLinkMemoryType.UInt8 => (IFormattable)b[0],
            LyLinkMemoryType.Int8 => unchecked((sbyte)b[0]),
            LyLinkMemoryType.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(b),
            LyLinkMemoryType.Int16 => BinaryPrimitives.ReadInt16LittleEndian(b),
            LyLinkMemoryType.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(b),
            LyLinkMemoryType.Int32 => BinaryPrimitives.ReadInt32LittleEndian(b),
            _ => BinaryPrimitives.ReadSingleLittleEndian(b)
        };
        return value.ToString(null, CultureInfo.InvariantCulture);
    }

    public static byte[] Encode(string text, LyLinkMemoryType type)
    {
        const NumberStyles integer = NumberStyles.Integer;
        var ci = CultureInfo.InvariantCulture;
        if (type == LyLinkMemoryType.Hex)
        {
            var packet = Packet.Create(text, WireFormat.Hex, LineEnding.None);
            if (packet.Error != null || packet.Bytes.Length == 0) throw new ArgumentException(packet.Error ?? "请输入 HEX 数据。");
            return packet.Bytes;
        }
        if (type == LyLinkMemoryType.Text)
        {
            if (text.Length == 0) throw new ArgumentException("请输入要查找的文本。");
            return new UTF8Encoding(false, true).GetBytes(text);
        }
        byte[] bytes = new byte[Width(type)];
        switch (type)
        {
            case LyLinkMemoryType.UInt8 when byte.TryParse(text, integer, ci, out var b): bytes[0] = b; break;
            case LyLinkMemoryType.Int8 when sbyte.TryParse(text, integer, ci, out var s): bytes[0] = unchecked((byte)s); break;
            case LyLinkMemoryType.UInt16 when ushort.TryParse(text, integer, ci, out var u16):
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, u16); break;
            case LyLinkMemoryType.Int16 when short.TryParse(text, integer, ci, out var i16):
                BinaryPrimitives.WriteInt16LittleEndian(bytes, i16); break;
            case LyLinkMemoryType.UInt32 when uint.TryParse(text, integer, ci, out var u32):
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, u32); break;
            case LyLinkMemoryType.Int32 when int.TryParse(text, integer, ci, out var i32):
                BinaryPrimitives.WriteInt32LittleEndian(bytes, i32); break;
            case LyLinkMemoryType.Float32 when float.TryParse(text, NumberStyles.Float, ci, out var f) && float.IsFinite(f):
                BinaryPrimitives.WriteSingleLittleEndian(bytes, f); break;
            default: throw new ArgumentException("数值格式错误或超出所选类型范围，小数点请用英文句点。");
        }
        return bytes;
    }

    public uint[] Find(ReadOnlySpan<byte> pattern)
    {
        if (pattern.Length is < 1 or > 256) throw new ArgumentException("查找长度应为 1–256 B。");
        List<uint> matches = [];
        for (int offset = 0; offset <= data.Length - pattern.Length;)
        {
            int found = data.AsSpan(offset).IndexOf(pattern);
            if (found < 0) break;
            offset += found;
            matches.Add(Start + (uint)offset);
            offset++; // Include overlapping patterns and unaligned fields.
        }
        return matches.ToArray();
    }

    public LyLinkMemoryEdit Prepare(uint address, string text, LyLinkMemoryType type)
    {
        var bytes = Encode(text, type);
        if (type == LyLinkMemoryType.Text || bytes.Length is not (1 or 2 or 4) || address % bytes.Length != 0)
            throw new ArgumentException("单次编辑仅支持 1、2、4 字节，地址必须按长度对齐。");
        if (Read(address, bytes.Length).SequenceEqual(bytes)) throw new ArgumentException("新旧值相同，无需写入。");
        return new(this, address, bytes);
    }

    internal LyLinkMemory Replace(LyLinkMemoryEdit edit)
    {
        if (edit.Owner != this) throw new InvalidOperationException("正在编辑的快照已失效。");
        byte[] copy = data.ToArray();
        edit.Bytes.CopyTo(copy, edit.Address - Start);
        var result = new LyLinkMemory(Target, Serial, Identity, copy, Simulated, Time);
        foreach (var (key, val) in refreshed) result.refreshed.Add(key, val);
        var time = DateTimeOffset.Now;
        for (uint offset = 0; offset < edit.Width; offset++) result.refreshed[edit.Address + offset] = time;
        return result;
    }
}

public sealed class LyLinkMemoryDemo
{
    private readonly LyLinkTargetInfo target = new("SRAM 示例", 0x1ba01477, 0x411fc231, 0x20000000, 4096);
    private readonly byte[] data = new byte[4096];
    private readonly string id = Guid.NewGuid().ToString("N");

    public LyLinkMemoryDemo()
    {
        "FluentBench  LY-Link"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x20), 600);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(0x24), 25.5f);
        "SENSOR_READY"u8.CopyTo(data.AsSpan(0x40));
        "SENSOR_OK"u8.CopyTo(data.AsSpan(0x94));
        for (int i = 0x100; i < data.Length; i++) data[i] = (byte)(i * 13);
    }

    public LyLinkMemory Read() => new(target, "模拟", id, data.ToArray(), true);
    public LyLinkMemory Commit(LyLinkMemoryEdit edit)
    {
        if (!edit.Owner.Simulated || edit.Owner.Identity != id ||
            !Read().Read(edit.Address, edit.Width).SequenceEqual(edit.Owner.Read(edit.Address, edit.Width)))
            throw new InvalidOperationException("模拟内存或原值已变化，请重新读取。");
        edit.Bytes.CopyTo(data, edit.Address - target.RamStart);
        return edit.Owner.Replace(edit);
    }
}
