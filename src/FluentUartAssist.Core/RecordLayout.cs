using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

[JsonConverter(typeof(JsonStringEnumConverter<GenerationRule>))]
public enum GenerationRule { Fixed, Step, Random, Sine, UnixMs }

public sealed record RecordColumn(string Name, ValueTypeCode Type, int Offset, string Order = "",
    GenerationRule Rule = GenerationRule.Fixed, string Value = "0", decimal Step = 0, int Length = 1, string Unit = "")
{
    internal PayloadField Field() => new() { Name = Name, ByteOffset = Offset, Type = Type, Length = Length, Order = Order, Unit = Unit };

    internal void Write(Span<byte> record, PayloadField field, long i, Random random, long start, decimal elapsed)
    {
        const NumberStyles style = NumberStyles.Float;
        byte[]? literal = null;
        Span<byte> bytes = stackalloc byte[8];
        int size = field.Size;
        if (field.Textual)
        {
            literal = Type switch
            {
                ValueTypeCode.HEX => Convert.FromHexString(Value.Replace(" ", "")),
                ValueTypeCode.ASCII when Value.Any(c => c > 127) => throw new FormatException($"{Name} 需要 ASCII。"),
                _ => Encoding.UTF8.GetBytes(Value)
            };
            if (literal.Length > size) throw new FormatException($"{Name} 超过字段长度。");
            Array.Resize(ref literal, size);
            bytes = literal;
        }
        else
        {
            decimal value = Rule == GenerationRule.UnixMs ? 0 : decimal.Parse(Value, style, CultureInfo.InvariantCulture);
            decimal n = Rule switch
            {
                GenerationRule.Step => value + i * Step,
                GenerationRule.Random => value + (decimal)random.NextDouble() * Step,
                GenerationRule.Sine => value + (decimal)Math.Sin(i * Math.PI / 10) * Step,
                GenerationRule.UnixMs => start + decimal.Round(elapsed, 0, MidpointRounding.AwayFromZero),
                _ => value
            };
            if (Type == ValueTypeCode.Float32) BinaryPrimitives.WriteSingleBigEndian(bytes, (float)n);
            else if (Type == ValueTypeCode.Float64) BinaryPrimitives.WriteDoubleBigEndian(bytes, (double)n);
            else
            {
                if (Rule is GenerationRule.Random or GenerationRule.Sine) n = decimal.Round(n);
                if (n != decimal.Truncate(n)) throw new FormatException($"{Name} 需要整数。");
                bool signed = Type is ValueTypeCode.Int8 or ValueTypeCode.Int16 or ValueTypeCode.Int32 or ValueTypeCode.Int64;
                decimal max = signed ? long.MaxValue >> (64 - 8 * size) : (decimal)(ulong.MaxValue >> (64 - 8 * size));
                if (n < (signed ? -max - 1 : 0) || n > max) throw new OverflowException($"第 {i + 1} 条 {Name} 超出 {Type} 范围。");
                BinaryPrimitives.WriteUInt64BigEndian(bytes, signed ? unchecked((ulong)(long)n) : (ulong)n);
                bytes = bytes[(8 - size)..];
            }
        }
        for (int j = 0; j < size; j++) record[Offset + (Order.Length == 0 ? j : Order[j] - 'A')] = bytes[j];
    }
}

public sealed record RecordLayout(string Name, string FileName, int RecordBytes, string HeaderHex, RecordColumn[] Fields, int Version = 1)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static RecordLayout Demo => new("环境监测", "SENSOR.DAT", 20, "53 45 4E 01",
    [
        new("序号", ValueTypeCode.UInt32, 0, "DCBA", GenerationRule.Step, "1", 1),
        new("时间戳", ValueTypeCode.Int64, 4, "HGFEDCBA", GenerationRule.UnixMs, Unit: "ms"),
        new("温度", ValueTypeCode.Float32, 12, "DCBA", GenerationRule.Sine, "24", 2, Unit: "°C"),
        new("电压", ValueTypeCode.UInt16, 16, "BA", GenerationRule.Random, "3290", 20, Unit: "mV"),
        new("标志", ValueTypeCode.HEX, 18, Value: "A0 01", Length: 2)
    ]);
    [JsonIgnore] public DataFormat Format => new("layout", "通用定长", Name, FileName, ["按字段规则"]);
    private byte[] Header => Convert.FromHexString(HeaderHex.Replace(" ", ""));
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static RecordLayout Parse(string text)
    {
        if (text.Length > 262144) throw new InvalidDataException("模板过大。");
        var layout = JsonSerializer.Deserialize<RecordLayout>(text, Json) ?? throw new InvalidDataException("模板为空。");
        layout.Validate();
        return layout;
    }

    public void Validate()
    {
        Format.Validate();
        if (Version != 1 || RecordBytes is < 1 or > 65536 || HeaderHex == null || HeaderHex.Length > 65536 ||
            Fields is not { Length: >= 1 and <= 128 }) throw new InvalidDataException("请检查模板版本、头部、记录长度和字段数量。");
        _ = Header;
        var occupied = new bool[RecordBytes];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in Fields)
        {
            if (col == null || !names.Add(col.Name) || !Enum.IsDefined(col.Rule) || col.Value == null ||
                col.Type is ValueTypeCode.BitField or ValueTypeCode.Bool or ValueTypeCode.BCD)
                throw new InvalidDataException("存在重复字段、空值或不支持的字段类型。");
            var field = col.Field();
            field.Validate(RecordBytes);
            if (field.Textual && col.Rule != GenerationRule.Fixed)
                throw new InvalidDataException("文本和 HEX 字段仅支持固定值。");
            for (int i = col.Offset; i < col.Offset + field.Size; i++)
            {
                if (occupied[i]) throw new InvalidDataException($"{col.Name} 和其他字段重叠。");
                occupied[i] = true;
            }
            col.Write(new byte[RecordBytes], field, 0, new Random(1), 0, 0);
        }
    }

    internal FileReply Execute(FileJob job, CancellationToken token)
    {
        byte[] header = Header, record = new byte[RecordBytes];
        var fields = Fields.Select(c => c.Field()).ToArray();
        var columns = fields.Select(f => f.Name + (f.Unit.Length == 0 ? "" : $" ({f.Unit})")).ToArray();
        if (job.Action == "generate")
        {
            if (job.Count > (2147483648L - header.Length) / RecordBytes) throw new ArgumentException("请分批生成，每次最多 2 GiB。");
            if (!DateTimeOffset.TryParseExact(job.Start, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var start) ||
                !decimal.TryParse(job.Interval, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal step) || step < .001m)
                throw new ArgumentException("请检查本地开始时间和间隔，最小间隔为 0.001 秒。");
            var random = new Random(unchecked((int)job.Seed));
            using var output = new FileStream(job.Output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            output.Write(header);
            for (long i = 0; i < (job.Preview ? Math.Min(job.Count, 5) : job.Count); i++)
            {
                token.ThrowIfCancellationRequested();
                for (int j = 0; j < fields.Length; j++)
                    Fields[j].Write(record, fields[j], i, random, start.ToUnixTimeMilliseconds(), i * step * 1000);
                output.Write(record);
            }
            return new();
        }
        using var input = File.OpenRead(job.Input);
        if (input.Length < header.Length + RecordBytes) throw new InvalidDataException("没有完整记录，请检查文件与模板。");
        byte[] prefix = new byte[header.Length];
        input.ReadExactly(prefix);
        if (!header.AsSpan().SequenceEqual(prefix)) throw new InvalidDataException("文件头与模板不匹配。");
        long count = (input.Length - header.Length) / RecordBytes;
        if (job.Offset >= count) throw new ArgumentException("条号超出范围。");
        input.Position = header.Length + job.Offset * RecordBytes;
        string[] ReadRow()
        {
            token.ThrowIfCancellationRequested();
            input.ReadExactly(record);
            return fields.Select(f =>
            {
                var value = f.Decode(record);
                return value.Status == "正常" ? value.Text : $"[{value.Status}] {value.Raw}";
            }).ToArray();
        }
        if (job.Action == "export")
        {
            using var writer = new StreamWriter(new FileStream(job.Output, FileMode.CreateNew), new UTF8Encoding(true), 65536);
            for (int j = 0; j < columns.Length; j++)
            {
                if (j > 0) writer.Write(',');
                WriteCsvText(writer, columns[j]);
            }
            writer.WriteLine();
            for (long i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                input.ReadExactly(record);
                for (int j = 0; j < fields.Length; j++)
                {
                    if (j > 0) writer.Write(',');
                    WriteCsvValue(writer, fields[j], record);
                }
                writer.WriteLine();
            }
            return new();
        }
        var rows = new string[Math.Min(count - job.Offset, job.Limit)][];
        for (int j = 0; j < rows.Length; j++) rows[j] = ReadRow();
        return new()
        {
            Columns = columns, Rows = rows, Header = HeaderHex, HeaderBytes = header.Length, Total = count,
            Trailing = (int)((input.Length - header.Length) % RecordBytes), RecordBytes = RecordBytes
        };
    }

    private static void WriteCsvText(StreamWriter writer, string value)
    {
        string text = value.Replace('\0', ' ').Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        writer.Write('"');
        if (text.TrimStart() is [ '=' or '+' or '-' or '@', .. ] &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) writer.Write('\'');
        writer.Write(text.Replace("\"", "\"\""));
        writer.Write('"');
    }

    // Layout validation runs once. Plain record columns have no transformations or alarm labels.
    // Stream the common numeric/hex cells without allocating a decoded model, byte array or string per cell.
    private static void WriteCsvValue(StreamWriter writer, PayloadField field, byte[] record)
    {
        static void Number<T>(StreamWriter output, T value) where T : ISpanFormattable
        {
            Span<char> buffer = stackalloc char[40];
            if (!value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
                throw new FormatException("数值过长。");
            output.Write('"');
            output.Write(buffer[..written]);
            output.Write('"');
        }

        var bytes = record.AsSpan(field.ByteOffset, field.Size);
        string order = field.Order;
        if (field.Type == ValueTypeCode.HEX)
        {
            const string hex = "0123456789ABCDEF";
            writer.Write('"');
            for (int j = 0; j < bytes.Length; j++)
            {
                byte b = bytes[order.Length == 0 ? j : order[j] - 'A'];
                if (j > 0) writer.Write(' ');
                writer.Write(hex[b >> 4]);
                writer.Write(hex[b & 15]);
            }
            writer.Write('"');
            return;
        }
        if (!field.Textual)
        {
            ulong n = 0;
            for (int j = 0; j < bytes.Length; j++)
                n = (n << 8) | bytes[order.Length == 0 ? j : order[j] - 'A'];
            switch (field.Type)
            {
                case ValueTypeCode.Int8: Number(writer, (sbyte)n); return;
                case ValueTypeCode.Int16: Number(writer, (short)n); return;
                case ValueTypeCode.Int32: Number(writer, (int)n); return;
                case ValueTypeCode.Int64: Number(writer, (long)n); return;
                case ValueTypeCode.Float32:
                    float single = BitConverter.UInt32BitsToSingle((uint)n);
                    if (float.IsFinite(single)) { Number(writer, single); return; }
                    break;
                case ValueTypeCode.Float64:
                    double real = BitConverter.UInt64BitsToDouble(n);
                    if (double.IsFinite(real)) { Number(writer, real); return; }
                    break;
                default: Number(writer, n); return;
            }
        }
        var value = field.Decode(record);
        WriteCsvText(writer, value.Status == "正常" ? value.Text : $"[{value.Status}] {value.Raw}");
    }
}
