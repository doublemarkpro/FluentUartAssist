using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

[JsonConverter(typeof(JsonStringEnumConverter<ValueTypeCode>))]
public enum ValueTypeCode
{
    UInt16, Int16, UInt32, Int32, Float32, Float64, UInt64, Int64, UInt8, Int8, Bool, BitField, ASCII, UTF8, HEX, BCD
}

public sealed record DecodedValue(string Name, string Format, string Raw, string Text, string Unit, string Status, double? Number)
{
    [JsonIgnore] public string Warning => Status == "正常" ? "" : Status;
}

public sealed record PayloadField
{
    public string Name { get; init; } = "新字段";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WireDisplay Display { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Watched { get; init; }
    public ValueTypeCode Type { get; init; }
    public int ByteOffset { get; init; }
    public string Order { get; init; } = "";
    public int Length { get; init; } = 2;
    public int Bit { get; init; }
    public int Bits { get; init; } = 1;
    public string Labels { get; init; } = "";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PayloadField, Func<double, double>> Compiled = new();
    private Func<double, double> Transform => Compiled.GetValue(this, f => Formula.Compile(f.Expression));
    public string Expression { get; init; } = "";
    public double Scale { get; init; } = 1;
    public double Bias { get; init; }
    public string Unit { get; init; } = "";
    public int Digits { get; init; } = -1;
    public double? Low { get; init; }
    public double? High { get; init; }

    [JsonIgnore] public int Size => Type switch
    {
        ValueTypeCode.Int8 or ValueTypeCode.UInt8 => 1,
        ValueTypeCode.UInt16 or ValueTypeCode.Int16 => 2,
        ValueTypeCode.Float32 or ValueTypeCode.UInt32 or ValueTypeCode.Int32 => 4,
        ValueTypeCode.Float64 or ValueTypeCode.UInt64 or ValueTypeCode.Int64 => 8,
        _ => Length
    };
    [JsonIgnore] public bool Textual => Type is ValueTypeCode.ASCII or ValueTypeCode.UTF8 or ValueTypeCode.HEX;
    [JsonIgnore] public string Layout => Order.Length == 0 ? Orders(Size)[0] : Order;
    [JsonIgnore] public string Format => $"+{ByteOffset} · {Type}" + (Size is > 1 and <= 8 ? " / " + Layout : "");

    public static string[] Orders(int size) => size switch
    {
        1 => ["A"], 2 => ["AB", "BA"], 4 => ["ABCD", "BADC", "CDAB", "DCBA"],
        8 => ["ABCDEFGH", "BADCFEHG", "GHEFCDAB", "EFGHABCD", "HGFEDCBA"],
        >= 3 and <= 26 => ["ABCDEFGHIJKLMNOPQRSTUVWXYZ"[..size]], _ => [""]
    };

    public void Validate(int capacity)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 48 || Name.Any(char.IsControl) ||
            Unit == null || Unit.Length > 24 || Order == null || Labels == null || Labels.Length > 512 ||
            !Enum.IsDefined(Type) || !Enum.IsDefined(Display))
            throw new ArgumentException("字段名、单位、位名称或类型无效。");
        _ = Transform;
        if (Size < 1 || Size > (Textual ? 250 : 8) || ByteOffset < 0 || ByteOffset > capacity - Size)
            throw new ArgumentException($"{Name} 超出有效范围，请检查字节偏移及长度（共 {capacity} 字节）。");
        if (Order != "" && (Size > 26 || Order.Length != Size || !Order.Order().SequenceEqual(Orders(Size)[0])))
            throw new ArgumentException($"字节序应为 {Orders(Size)[0]} 的排列，不能重复或缺失。");
        if (!double.IsFinite(Scale) || !double.IsFinite(Bias) || Digits is < -1 or > 12 ||
            Low is double l && !double.IsFinite(l) || High is double h && !double.IsFinite(h) || Low > High)
            throw new ArgumentException("比例、偏置、小数位或上下限无效。");
        if (Type is ValueTypeCode.BitField or ValueTypeCode.Bool &&
            (Bit < 0 || Bit >= Size * 8 || Type == ValueTypeCode.BitField && (Bits < 1 || Bits > Size * 8 - Bit)))
            throw new ArgumentException("位范围超出字段长度，最低位从 0 开始。");
    }

    public DecodedValue Decode(byte[]? payload)
    {
        if (payload == null) return new(Name, Format, "—", "—", Unit, "待读取", null);
        Validate(payload.Length);
        var raw = payload.AsSpan(ByteOffset, Size);
        var bytes = raw.ToArray();
        for (int i = 0; i < Order.Length; i++) bytes[i] = raw[Order[i] - 'A'];
        string hex = Packet.FormatHex(raw.ToArray());
        try
        {
            if (Textual)
            {
                string s = Type switch
                {
                    ValueTypeCode.HEX => Packet.FormatHex(bytes),
                    ValueTypeCode.ASCII when bytes.Any(v => v > 127) => throw new FormatException("非 ASCII 数据"),
                    _ => new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\0')
                };
                return new(Name, Format, hex, s, Unit, "正常", null);
            }

            ulong n = 0;
            foreach (byte b in bytes) n = (n << 8) | b;
            int width = Type == ValueTypeCode.Bool ? 1 : Bits;
            object exact = Type switch
            {
                ValueTypeCode.Int8 => (object)(sbyte)n, ValueTypeCode.Int16 => (short)n, ValueTypeCode.Int32 => (int)n,
                ValueTypeCode.Int64 => (long)n, ValueTypeCode.Float32 => BinaryPrimitives.ReadSingleBigEndian(bytes),
                ValueTypeCode.Float64 => BinaryPrimitives.ReadDoubleBigEndian(bytes),
                ValueTypeCode.Bool or ValueTypeCode.BitField => (n >> Bit) & (ulong.MaxValue >> (64 - width)),
                ValueTypeCode.BCD => ulong.TryParse(Convert.ToHexString(bytes), out ulong bcd) ? bcd : throw new FormatException("无效 BCD"),
                _ => n
            };
            double value = Convert.ToDouble(exact, CultureInfo.InvariantCulture);
            value = Transform(value) * Scale + Bias;
            if (!double.IsFinite(value)) throw new FormatException("非有限数值");
            string text = Digits >= 0 ? value.ToString("F" + Digits, CultureInfo.InvariantCulture) :
                Scale == 1 && Bias == 0 && string.IsNullOrWhiteSpace(Expression) ? Type == ValueTypeCode.BCD ? Convert.ToHexString(bytes) :
                Convert.ToString(exact, CultureInfo.InvariantCulture)! : value.ToString("G15", CultureInfo.InvariantCulture);
            if (Type is ValueTypeCode.Bool or ValueTypeCode.BitField && Labels.Length > 0)
            {
                var flags = Labels.Split(',').Take(width).Where((item, i) => item.Trim().Length != 0 && ((n >> (Bit + i)) & 1) == 1);
                text = (text + " " + string.Join(" · ", flags)).TrimEnd();
            }
            return new(Name, Format, hex, text, Unit, value < Low ? "低报警" : value > High ? "高报警" : "正常", value);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or ArithmeticException)
        {
            return new(Name, Format, hex, "—", Unit, ex is DecoderFallbackException ? "无效 UTF-8" : ex.Message, null);
        }
    }
}
