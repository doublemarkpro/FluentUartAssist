using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

public sealed record FrameSpec
{
    public string Name { get; init; } = "";
    public int MinimumLength { get; init; }
    public WordChecksum? WordCheck { get; init; }
    public FrameLayout[] Layouts { get; init; } = [];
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
        int maximum = FixedLength > 0 ? FixedLength : Math.Min(MaxSize, (LengthSize == 1 ? 255 : 65535) + Adjustment);
        int capacity = maximum - (Algorithm?.Width ?? 0) / 8;
        if (Name == null || Name.Length > 80 || Name.Any(char.IsControl) ||
            MinimumLength < 0 || MinimumLength > maximum)
            throw new ArgumentException("请检查协议名称及最小帧长。");
        if (WordCheck is { } word && (Check != "" || word.Offset < Header.Length ||
            word.Offset > capacity - 2 || !Enum.IsDefined(word.Carry)))
            throw new ArgumentException("帧内校验位置无效，或与帧尾校验冲突。");
        if (capacity < (FixedLength > 0 ? Header.Length : LengthOffset + LengthSize) || capacity <= Skip)
            throw new ArgumentException("总长不足以包含帧头、长度字段或校验。");
        if (Fields == null || Fields.Length > 128 || Fields.Any(f => f == null) ||
            Fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Fields.Length)
            throw new ArgumentException("字段名称不能重复，最多 128 项。");
        foreach (var f in Fields) f.Validate(capacity);
        if (Layouts == null || Layouts.Length > 2048) throw new ArgumentException("最多支持 2048 个分支。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (var layout in Layouts)
        {
            if (layout == null || string.IsNullOrWhiteSpace(layout.Name) || layout.Name.Length > 100 ||
                layout.Name.Any(char.IsControl) || !names.Add(layout.Name))
                throw new ArgumentException("分支名不能为空、重复或超过 100 字。");
            if (layout.When == null || layout.When.Length is < 1 or > 32 ||
                layout.When.Any(m => m == null || m.Offset < 0 || m.Offset >= capacity ||
                    m.Mask == 0 || (m.Value & m.Mask) != m.Value))
                throw new ArgumentException($"「{layout.Name}」匹配条件无效。");
            if (layout.Fields == null || layout.Fields.Length > 512 || (count += layout.Fields.Length) > 32768)
                throw new ArgumentException("单个分支最多 512 个字段，分支字段总数最多 32768 个。");
            var fields = new HashSet<string>(Fields.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var field in layout.Fields)
            {
                if (field == null || !fields.Add(field.Name)) throw new ArgumentException($"「{layout.Name}」字段为空或重名。");
                field.Validate(capacity);
            }
        }
    }

    public static byte[] Sample()
    {
        byte[] data = [0xAA, 0x55, 1, 3, 4, 0x41, 0xCC, 0, 0];
        return [.. data, .. Checksums.Calculate(data, Checksum.Modbus)];
    }
}

public sealed record WireFrame(DateTime Time, byte[] Bytes, string Status, DecodedValue[] Values)
{
    // One-based source range for a pasted log. Live and plain HEX frames have no source line.
    public WireTextRange[] SourceRanges { get; init; } = [];
    public int FirstLine { get; init; }
    public int LastLine { get; init; }
    public FrameLayout? Layout { get; init; }
    public bool Valid => Status == "正常";
}

public sealed class WireParser
{
    private readonly FrameSpec _spec;
    private readonly CheckAlgorithm? _check;
    private readonly List<byte> _pending = [];
    private readonly byte[] _frame = new byte[FrameSpec.MaxSize];
    public int Pending => _pending.Count;

    internal void ResetPending() => _pending.Clear();

    public WireParser(FrameSpec spec)
    {
        spec.Validate();
        _spec = spec;
        _check = spec.Algorithm;
    }

    public void Feed(ReadOnlySpan<byte> input, DateTime time, Action<WireFrame> emit)
        => FeedLocated(input, time, (frame, _, _) => emit(frame));

    // Extract a finite stream, retaining each byte at most once. The offsets
    // are in raw wire bytes, before escape removal, for both text and waveform lookup.
    internal void FeedCapture(byte[] data, DateTime time, Action<WireFrame, int, int> emit, CancellationToken token)
    {
        ResetPending();
        int count = data.Length;
        WireFrame? rejected = null;
        int from = 0, until = 0;
        // A corrupt length can overlap the next real frame. Charge each source
        // byte once, and show only the fragment before the recovered header.
        void FinishRejected(int next)
        {
            if (rejected == null) return;
            int end = Math.Min(next, until);
            if (end < until || rejected.Status == "帧不完整")
            {
                var bytes = data.AsSpan(from, end - from);
                rejected = rejected with { Bytes = PartialBytes(bytes), Status = "帧不完整" };
            }
            emit(rejected, from, end - from);
            rejected = null;
        }

        FeedLocated(data, time, (frame, offset, length) =>
        {
            token.ThrowIfCancellationRequested();
            FinishRejected(offset);
            if (frame.Valid) emit(frame, offset, length);
            else
            {
                rejected = frame;
                from = offset;
                until = frame.Status == "帧不完整" ? count : offset + length;
            }
        }, endOfCapture: true);
        FinishRejected(count);
        ResetPending();
    }

    private byte[] PartialBytes(ReadOnlySpan<byte> raw)
    {
        if (!_spec.Escaped) return raw.ToArray();
        var bytes = new List<byte>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
            bytes.Add(i >= _spec.Header.Length && raw[i] == 0x7D && i + 1 < raw.Length
                ? (byte)(raw[++i] ^ 0x20) : raw[i]);
        return bytes.ToArray();
    }

    // Offsets refer to the original wire bytes (pending prefix plus input), before unescaping.
    internal void FeedLocated(ReadOnlySpan<byte> input, DateTime time, Action<WireFrame, int, int> emit,
        bool endOfCapture = false)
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
                if (total > FrameSpec.MaxSize || total < s.MinimumLength || total - trailer < prefix ||
                    total - trailer <= s.Skip || s.WordCheck is { } w && total < w.Offset + 2)
                { total = -1; break; }
            }
            if (count < total)
            {
                if (!endOfCapture) break;
                // A bad length near EOF must not hide another complete packet. Only
                // claim the header here, leaving the unknown tail to the mixed decoder.
                emit(new(time, [.. s.Header], "帧不完整", []), pos, s.Header.Length);
                pos++;
                continue;
            }
            var data = _frame[..count];
            int end = count - trailer;
            string status = "正常";
            if (total < 0) status = "长度无效";
            else if (s.WordCheck is { } word)
            {
                int a = data[word.Offset], b = data[word.Offset + 1];
                if (word.Calculate(data, s.Skip) != (s.HighFirst ? a * 256 + b : a + b * 256)) status = "校验失败";
            }
            else if (_check != null && !_check.ToBytes(_check.Calculate(data.AsSpan(s.Skip, end - s.Skip)), s.HighFirst)
                .AsSpan().SequenceEqual(data.AsSpan(end))) status = "校验失败";
            if (status != "正常")
            {
                emit(new(time, data, status, []), pos, next - pos);
                pos++; // A truncated packet may already contain part of the next header.
                continue;
            }
            var layout = s.Layouts.Length == 0 ? null : s.Layouts.FirstOrDefault(l => l.Matches(data.AsSpan(0, end)));
            var fields = layout == null ? s.Fields : s.Fields.Concat(layout.Fields);
            var values = fields.Select(f => f.ByteOffset + f.Size <= end ? f.Decode(data) :
                new DecodedValue(f.Name, f.Format, "—", "—", f.Unit, "长度不足", null)).ToArray();
            emit(new(time, data, status, values) { Layout = layout }, pos, next - pos);
            pos = next;
        }
        if (pos > 0) _pending.RemoveRange(0, pos);
    }
}
