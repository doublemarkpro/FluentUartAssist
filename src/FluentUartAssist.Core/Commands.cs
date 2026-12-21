using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FluentUartAssist.Core;

public enum Checksum { None, Modbus, Sum8, Xor8 }

public sealed record CommandSpec(string Name, string Payload, WireFormat Format = WireFormat.Text,
    LineEnding Ending = LineEnding.None, Charset Encoding = Charset.Utf8,
    bool Escapes = false, Checksum Check = Checksum.None, string Group = "常用", string Trigger = "", int DelayMs = 0,
    int RepeatCount = 1)
{
    public Packet Pattern() => Packet.Create(Trigger, Format, LineEnding.None, Encoding, Escapes);

    public Packet Build()
    {
        if (!Enum.IsDefined(Format) || !Enum.IsDefined(Ending) || !Enum.IsDefined(Encoding) || !Enum.IsDefined(Check))
            return new([], "", "无法识别的指令选项");
        var packet = Packet.Create(Payload, Format, Ending, Encoding, Escapes);
        if (packet.Bytes.Length == 0 || Check == Checksum.None) return packet;
        var extra = Checksums.Calculate(packet.Bytes, Check);
        if (packet.Bytes.Length + extra.Length > Packet.MaxLength) return new([], "", "附加校验后超过 64 KiB");
        var suffix = (packet.Suffix + " " + Packet.FormatHex(extra)).Trim();
        return new([.. packet.Bytes, .. extra], suffix, null);
    }

    public static List<CommandSpec> Examples() =>
    [
        new("连接测试", "AT", Ending: LineEnding.CrLf),
        new("设备信息", "AT+INFO?", Ending: LineEnding.CrLf),
        new("读取温湿度", "AT+READ?", Ending: LineEnding.CrLf),
        new("回环应答", "PONG", Group: "示例", Trigger: "PING"),
        new("读取寄存器", "01 03 00 00 00 02", WireFormat.Hex, Check: Checksum.Modbus, Group: "Modbus RTU")
    ];

    public static List<CommandSpec> Load(string path)
    {
        if (!File.Exists(path)) return Examples();
        var result = JsonSerializer.Deserialize<List<CommandSpec>>(File.ReadAllText(path)) ?? throw new InvalidDataException();
        if (result.Any(x => x == null || string.IsNullOrWhiteSpace(x.Name) || string.IsNullOrWhiteSpace(x.Group)
            || x.Payload == null || x.Build().Bytes.Length == 0 || x.RepeatCount is < 1 or > 10000 ||
            x.Trigger == null || x.DelayMs is < 0 or > 3600000)) throw new InvalidDataException("指令库包含无效数据");
        return result;
    }
}

public static class Checksums
{
    public static byte[] Calculate(ReadOnlySpan<byte> bytes, Checksum mode)
    {
        if (mode == Checksum.None) return [];
        int value = mode == Checksum.Modbus ? 0xffff : 0;
        foreach (byte b in bytes)
        {
            if (mode == Checksum.Sum8) value = (value + b) & 255;
            else
            {
                value ^= b;
                if (mode == Checksum.Modbus)
                    for (int i = 0; i < 8; i++)
                        value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ 0xa001;
            }
        }
        return mode == Checksum.Modbus ? [(byte)value, (byte)(value >> 8)] : [(byte)value];
    }
}

internal static class EscapedText
{
    public static byte[] Encode(string text, Encoding encoding)
    {
        var data = new List<byte>();
        int first = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\') continue;
            if (i > first) data.AddRange(encoding.GetBytes(text[first..i]));
            if (++i == text.Length) throw new FormatException("转义符后缺少字符");
            if (text[i] == 'x' && i + 2 < text.Length && byte.TryParse(text.AsSpan(i + 1, 2),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var raw))
            {
                data.Add(raw);
                i += 2;
            }
            else data.Add(text[i] switch
            {
                'r' => 13, 'n' => 10, 't' => 9, '0' => 0, '\\' => 92,
                _ => throw new FormatException($"第 {i} 个字符处的转义无效")
            });
            first = i + 1;
        }
        if (first < text.Length) data.AddRange(encoding.GetBytes(text[first..]));
        return data.ToArray();
    }
}

// A bound destination: a serial port, a network peer/topic, or one GATT characteristic.
public interface IPacketSender
{
    Task SendAsync(byte[] data, CancellationToken token = default);
}

public static class Transmissions
{
    public static async Task RepeatAsync(IPacketSender session, byte[] data, int intervalMs, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(intervalMs, 10);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await session.SendAsync(data, token).ConfigureAwait(false);
            await Task.Delay(intervalMs, token).ConfigureAwait(false);
        }
    }
}
