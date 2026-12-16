using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

public sealed record FrameSpec
{
    public byte[] Header { get; init; } = [0xAA, 0x55];
    public int FixedLength { get; init; }
    public int LengthOffset { get; init; } = 4;
    public int LengthSize { get; init; } = 1;
    public bool LittleEndian { get; init; }
    public int Adjustment { get; init; } = 7;
    public string Check { get; init; } = "CRC-16/MODBUS";
    public int Skip { get; init; }
    public bool HighFirst { get; init; }
    public bool Escaped { get; init; }
    public PayloadField[] Fields { get; init; } =
    [
        new() { Name = "设备地址", ByteOffset = 2, Type = ValueTypeCode.UInt8 },
        new() { Name = "功能码", ByteOffset = 3, Type = ValueTypeCode.UInt8 },
        new() { Name = "数据长度", ByteOffset = 4, Type = ValueTypeCode.UInt8 },
        new() { Name = "温度", ByteOffset = 5, Type = ValueTypeCode.Float32, Unit = "°C" }
    ];

    [JsonIgnore] public CheckAlgorithm? Algorithm => CheckAlgorithm.Presets.FirstOrDefault(a => a.Name == Check);
    public const int MaxSize = 4096;
    public void Validate()
    {
        if (Header == null || Header.Length is < 1 or > 32) throw new ArgumentException("请输入 1 至 32 字节的帧头。");
        if (Check != "" && Algorithm == null) throw new ArgumentException("校验算法无效。");
        if (FixedLength is < 0 or > MaxSize || Skip is < 0 or >= MaxSize ||
            LengthSize is not (1 or 2) || LengthOffset is < 0 or >= MaxSize || Adjustment is < -MaxSize or > MaxSize ||
            (FixedLength == 0 && LengthOffset < Header.Length)) throw new ArgumentException("请检查长度字段及校验起点。");
        int capacity = FixedLength > 0 ? FixedLength : Math.Min(MaxSize, (LengthSize == 1 ? 255 : 65535) + Adjustment);
        capacity -= (Algorithm?.Width ?? 0) / 8;
        if (capacity < (FixedLength > 0 ? Header.Length : LengthOffset + LengthSize) || capacity <= Skip)
            throw new ArgumentException("总长不足以包含帧头、长度字段或校验。");
        if (Fields == null || Fields.Length > 128 || Fields.Any(f => f == null) ||
            Fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Fields.Length)
            throw new ArgumentException("字段名称不能重复，最多 128 项。");
        foreach (var f in Fields) f.Validate(capacity);
    }

    public static byte[] Sample()
    {
        byte[] data = [0xAA, 0x55, 1, 3, 4, 0x41, 0xCC, 0, 0];
        return [.. data, .. Checksums.Calculate(data, Checksum.Modbus)];
    }
}

public sealed record WireFrame(DateTime Time, byte[] Bytes, string Status, DecodedValue[] Values)
{
    public bool Valid => Status == "正常";
}

public sealed class WireParser
{
    private readonly FrameSpec _spec;
    private readonly CheckAlgorithm? _check;
    private readonly List<byte> _pending = [];
    private readonly byte[] _frame = new byte[FrameSpec.MaxSize];
    public int Pending => _pending.Count;

    public WireParser(FrameSpec spec)
    {
        spec.Validate();
        _spec = spec;
        _check = spec.Algorithm;
    }

    public void Feed(ReadOnlySpan<byte> input, DateTime time, Action<WireFrame> emit)
    {
        var s = _spec;
        int trailer = (_check?.Width ?? 0) / 8;
        _pending.AddRange(input);
        var raw = CollectionsMarshal.AsSpan(_pending);
        int pos = 0;
        while (pos < raw.Length)
        {
            int skip = raw[pos..].IndexOf(s.Header.AsSpan());
            if (skip < 0)
            {
                // Retain only a possible prefix when a header straddles two reads.
                pos = Math.Max(pos, raw.Length - s.Header.Length + 1);
                while (pos < raw.Length && !s.Header.AsSpan().StartsWith(raw[pos..])) pos++;
                break;
            }
            pos += skip;
            s.Header.CopyTo(_frame, 0);
            int count = s.Header.Length, next = pos + count;
            int prefix = s.LengthOffset + s.LengthSize;
            int total = s.FixedLength > 0 ? s.FixedLength : prefix;
            while (count < total && next < raw.Length)
            {
                byte b = raw[next++];
                if (s.Escaped && b == 0x7D)
                {
                    if (next == raw.Length) break;
                    b = (byte)(raw[next++] ^ 0x20);
                }
                _frame[count++] = b;
                if (s.FixedLength != 0 || count != prefix) continue;
                int length = _frame[s.LengthOffset];
                if (s.LengthSize == 2)
                {
                    int second = _frame[s.LengthOffset + 1];
                    length = s.LittleEndian ? length + second * 256 : length * 256 + second;
                }
                total = length + s.Adjustment;
                if (total > FrameSpec.MaxSize || total - trailer < prefix || total - trailer <= s.Skip)
                { total = -1; break; }
            }
            if (count < total) break;
            var data = _frame[..count];
            int end = count - trailer;
            string status = "正常";
            if (total < 0) status = "长度无效";
            else if (_check != null && !_check.ToBytes(_check.Calculate(data.AsSpan(s.Skip, end - s.Skip)), s.HighFirst)
                .AsSpan().SequenceEqual(data.AsSpan(end))) status = "校验失败";
            if (status != "正常")
            {
                emit(new(time, data, status, []));
                pos++; // A truncated packet may already contain part of the next header.
                continue;
            }
            var values = s.Fields.Select(f => f.ByteOffset + f.Size <= end ? f.Decode(data) :
                new DecodedValue(f.Name, f.Format, "—", "—", f.Unit, "长度不足", null)).ToArray();
            emit(new(time, data, status, values));
            pos = next;
        }
        if (pos > 0) _pending.RemoveRange(0, pos);
    }
}
