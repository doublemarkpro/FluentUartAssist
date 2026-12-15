using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

[JsonConverter(typeof(JsonStringEnumConverter<AddressView>))]
public enum AddressView { Zero, One, Plc, Hex }

public static class RegisterAddress
{
    private static char Prefix(byte function) => function switch
    {
        1 => '0', 2 => '1', 3 => '4', 4 => '3', _ => throw new ArgumentException("地址区无效。")
    };

    public static string Format(int address, byte function, AddressView view)
    {
        if (address is < 0 or > 65535) throw new ArgumentException("地址超出 0 至 65535。");
        return view switch
        {
            AddressView.Zero => address.ToString(CultureInfo.InvariantCulture),
            AddressView.One => (address + 1).ToString(CultureInfo.InvariantCulture),
            AddressView.Hex => $"0x{address:X4}",
            AddressView.Plc => Prefix(function) + (address + 1).ToString(address < 9999 ? "D4" : "D5", CultureInfo.InvariantCulture),
            _ => throw new ArgumentException("地址格式无效。")
        };
    }

    public static int Parse(string text, byte function, AddressView view)
    {
        var s = text.Trim();
        if (view == AddressView.Plc)
        {
            if (s.Length is not (5 or 6) || s[0] != Prefix(function) || !s.All(char.IsAsciiDigit))
                throw new ArgumentException($"地址区与功能码不符，请填写 {Prefix(function)} 开头的 5 或 6 位 PLC 地址。");
            s = s[1..];
        }
        if (view == AddressView.Hex && !s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = "0x" + s;
        return view switch
        {
            AddressView.Zero or AddressView.Hex => ModbusRequest.Number(s, "地址"),
            AddressView.One or AddressView.Plc => ModbusRequest.Number(s, "地址", 1, 65536) - 1,
            _ => throw new ArgumentException("地址格式无效。")
        };
    }
}

public static class RegisterWriter
{
    public static ModbusRequest Prepare(PollGroup group, PayloadField field, string input, string inverse, ModbusMode mode)
    {
        if (group.Function != 3 || field.ByteOffset % 2 != 0 || field.Type is not
            (ValueTypeCode.UInt16 or ValueTypeCode.Int16 or ValueTypeCode.UInt32 or ValueTypeCode.Int32 or
             ValueTypeCode.UInt64 or ValueTypeCode.Int64 or ValueTypeCode.Float32 or ValueTypeCode.Float64))
            throw new ArgumentException("仅支持保持寄存器中从整字开始的 16、32、64 位数值字段。");
        field.Validate(group.PayloadLength);
        if (group.Unit == 0 && mode != ModbusMode.Tcp) throw new ArgumentException("不允许广播写入。");
        if (string.IsNullOrWhiteSpace(inverse) && (!string.IsNullOrWhiteSpace(field.Expression) || field.Scale == 0))
            throw new ArgumentException("请填写完整反算公式，将工程值 x 转为原始数值。");

        byte[] bytes = new byte[field.Size];
        try
        {
            var culture = CultureInfo.InvariantCulture;
            if (!double.TryParse(input, NumberStyles.Float, culture, out double value) || !double.IsFinite(value))
                throw new ArgumentException("请输入有限数值，小数点使用 .");
            bool manual = !string.IsNullOrWhiteSpace(inverse);
            double raw = manual ? Formula.Compile(inverse)(value) : (value - field.Bias) / field.Scale;
            if (!double.IsFinite(raw)) throw new OverflowException();
            if (field.Type == ValueTypeCode.Float64) BinaryPrimitives.WriteDoubleBigEndian(bytes, raw);
            else if (field.Type == ValueTypeCode.Float32)
            {
                float single = (float)raw;
                if (!float.IsFinite(single) || (single == 0 && raw != 0)) throw new OverflowException();
                BinaryPrimitives.WriteSingleBigEndian(bytes, single);
            }
            else
            {
                // Preserve 64-bit decimal inputs and avoid binary rounding for scales such as 0.1.
                decimal Exact(double number) => decimal.Parse(number.ToString("R", culture), NumberStyles.Float, culture);
                if (manual && Math.Abs(raw) >= 9007199254740992d)
                    throw new ArgumentException("反算公式超出可精确表示的整数范围。");
                decimal n = manual ? Exact(raw) :
                    (decimal.Parse(input, NumberStyles.Float, culture) - Exact(field.Bias)) / Exact(field.Scale);
                if (n != decimal.Truncate(n)) throw new ArgumentException("反算结果不是整数，请调整输入或反算公式。");
                switch (field.Type)
                {
                    case ValueTypeCode.Int16: BinaryPrimitives.WriteInt16BigEndian(bytes, (short)n); break;
                    case ValueTypeCode.UInt16: BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)n); break;
                    case ValueTypeCode.Int32: BinaryPrimitives.WriteInt32BigEndian(bytes, (int)n); break;
                    case ValueTypeCode.UInt32: BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)n); break;
                    case ValueTypeCode.Int64: BinaryPrimitives.WriteInt64BigEndian(bytes, (long)n); break;
                    case ValueTypeCode.UInt64: BinaryPrimitives.WriteUInt64BigEndian(bytes, (ulong)n); break;
                }
            }
        }
        catch (Exception ex) when (ex is ArithmeticException or FormatException)
        {
            throw new ArgumentException("反算失败，请检查公式或目标类型的数值范围。", ex);
        }

        byte[] wire = new byte[bytes.Length];
        string layout = field.Layout;
        for (int i = 0; i < bytes.Length; i++) wire[layout[i] - 'A'] = bytes[i];
        var words = Enumerable.Range(0, bytes.Length / 2).Select(i => $"0x{wire[i * 2]:X2}{wire[i * 2 + 1]:X2}");
        var cmd = new ModbusRequest(mode, (byte)(bytes.Length == 2 ? 6 : 16), group.Unit.ToString(),
            (group.Address + field.ByteOffset / 2).ToString(), string.Join(" ", words));
        cmd.Build();
        return cmd;
    }
}
