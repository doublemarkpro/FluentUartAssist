using System.Globalization;

namespace FluentUartAssist.Core;

public sealed record CrcParameters(int Width, uint Polynomial, uint Initial, uint XorOut, bool ReflectInput, bool ReflectOutput)
{
    public uint Calculate(ReadOnlySpan<byte> data)
    {
        if (Width is not (8 or 16 or 32)) throw new ArgumentException("CRC 位宽须为 8、16 或 32。");
        uint mask = uint.MaxValue >> (32 - Width);
        if (Polynomial == 0 || Polynomial > mask || Initial > mask || XorOut > mask)
            throw new ArgumentException($"参数须在 {Width} 位范围内，且多项式不能为零。");

        static uint Reverse(uint n, int bits)
        {
            uint result = 0;
            for (int i = 0; i < bits; i++, n >>= 1) result = (result << 1) | (n & 1);
            return result;
        }

        uint value = Initial, top = 1u << (Width - 1);
        foreach (byte b in data)
        {
            value ^= (ReflectInput ? Reverse(b, 8) : b) << (Width - 8);
            for (int bit = 0; bit < 8; bit++)
                value = (value << 1) ^ ((value & top) != 0 ? Polynomial : 0);
        }
        return (ReflectOutput ? Reverse(value, Width) : value & mask) ^ XorOut;
    }
}

public sealed record CheckAlgorithm(string Name, int Width, CrcParameters? Crc = null)
{
    public static IReadOnlyList<CheckAlgorithm> Presets { get; } =
    [
        new("CRC-16/MODBUS", 16, new(16, 0x8005, 0xffff, 0, true, true)),
        new("CRC-16/MAXIM", 16, new(16, 0x8005, 0, 0xffff, true, true)),
        new("CRC-16/ARC (IBM)", 16, new(16, 0x8005, 0, 0, true, true)),
        new("CRC-16/CCITT-FALSE", 16, new(16, 0x1021, 0xffff, 0, false, false)),
        new("CRC-16/XMODEM", 16, new(16, 0x1021, 0, 0, false, false)),
        new("CRC-16/X-25", 16, new(16, 0x1021, 0xffff, 0xffff, true, true)),
        new("CRC-16/KERMIT", 16, new(16, 0x1021, 0, 0, true, true)),
        new("CRC-8/SMBUS", 8, new(8, 7, 0, 0, false, false)),
        new("CRC-8/MAXIM", 8, new(8, 0x31, 0, 0, true, true)),
        new("CRC-32/ISO-HDLC", 32, new(32, 0x04c11db7, 0xffffffff, 0xffffffff, true, true)),
        new("CRC-32C", 32, new(32, 0x1edc6f41, 0xffffffff, 0xffffffff, true, true)),
        new("SUM-8", 8), new("SUM-16", 16), new("XOR-8", 8), new("LRC-8", 8)
    ];

    public uint Calculate(ReadOnlySpan<byte> bytes)
    {
        if (Crc != null) return Crc.Calculate(bytes);
        uint sum = 0, xor = 0;
        foreach (byte b in bytes) { sum += b; xor ^= b; }
        return Name switch
        {
            "SUM-8" => sum & 255, "SUM-16" => sum & 65535, "XOR-8" => xor, "LRC-8" => (0u - sum) & 255,
            _ => throw new ArgumentException("未知校验算法。")
        };
    }

    public byte[] ToBytes(uint result, bool highFirst)
    {
        byte[] bytes = new byte[Width / 8];
        for (int i = 0; i < bytes.Length; i++, result >>= 8)
            bytes[highFirst ? bytes.Length - 1 - i : i] = (byte)result;
        return bytes;
    }

    public static uint ParseHex(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var n)
            ? n : throw new ArgumentException("CRC 参数请填写十六进制数。");
    }

    public static byte[] Input(string text, bool hex)
    {
        if (!hex && text.Any(c => c > 127)) throw new ArgumentException("ASCII 仅支持 0 至 127，请改用 HEX 输入。");
        var packet = Packet.Create(text, hex ? WireFormat.Hex : WireFormat.Text, LineEnding.None);
        if (packet.Error != null) throw new ArgumentException(packet.Error);
        return packet.Bytes;
    }
}

public sealed record AsciiCode(byte Value)
{
    private static readonly string[] Names =
    [
        "NUL", "SOH", "STX", "ETX", "EOT", "ENQ", "ACK", "BEL", "BS", "HT", "LF", "VT", "FF", "CR", "SO", "SI",
        "DLE", "DC1", "DC2", "DC3", "DC4", "NAK", "SYN", "ETB", "CAN", "EM", "SUB", "ESC", "FS", "GS", "RS", "US", "SPACE"
    ];
    public static IReadOnlyList<AsciiCode> All { get; } = Enumerable.Range(0, 128).Select(n => new AsciiCode((byte)n)).ToArray();
    public string Symbol => Value switch { <= 32 => Names[Value], 127 => "DEL", _ => ((char)Value).ToString() };
    public string Decimal => Value.ToString(CultureInfo.InvariantCulture);
    public string Hex => $"0x{Value:X2}";
    public string Octal => Convert.ToString(Value, 8).PadLeft(3, '0');
    public string Binary => Convert.ToString(Value, 2).PadLeft(8, '0');
    public string Escaped => Value switch
    {
        0 => @"\0", 9 => @"\t", 10 => @"\n", 13 => @"\r", 92 => @"\\",
        < 32 or 127 => $@"\x{Value:X2}", _ => ((char)Value).ToString()
    };
    public bool Matches(string query) => query.Length == 0 || Symbol.Contains(query,
        query.Length == 1 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ||
        Decimal == query || Hex.Equals(query, StringComparison.OrdinalIgnoreCase) ||
        Binary == query || Octal == query || Escaped == query;

    public CommandSpec AppendTo(CommandSpec item)
    {
        if (item.Format == WireFormat.Hex)
        {
            var body = Packet.Create(item.Payload, WireFormat.Hex, LineEnding.None);
            if (body.Error != null) throw new ArgumentException(body.Error);
            return item with { Payload = (item.Payload.TrimEnd() + $" {Value:X2}").TrimStart() };
        }
        if (!item.Escapes && Value is >= 32 and < 127)
            return item with { Payload = item.Payload + (char)Value };
        string existing = item.Escapes ? item.Payload : item.Payload.Replace(@"\", @"\\");
        return item with { Payload = existing + Escaped, Escapes = true };
    }
}
