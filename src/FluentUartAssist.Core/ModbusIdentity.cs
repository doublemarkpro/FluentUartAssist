using System.Text;

namespace FluentUartAssist.Core;

public static class ModbusIdentity
{
    internal static int Length(IReadOnlyList<byte> frame)
    {
        if (frame.Count < 8) return -1;
        int cursor = 8;
        for (int i = 0; i < frame[7]; i++)
        {
            if (cursor + 2 > frame.Count) return -1;
            cursor += 2 + frame[cursor + 1];
            if (cursor > 254) throw new InvalidDataException("设备标识超出帧长度。");
        }
        return cursor;
    }

    public static string Describe(byte fn, byte[] payload)
    {
        if (fn == 8) return "回送匹配   " + Packet.FormatHex(payload);
        if (fn == 17 && payload.Length >= 2) return $"服务器 ID {payload[0]}   ·   运行状态 0x{payload[1]:X2}   ·   {Packet.FormatHex(payload)}";
        if (fn != 43 || payload.Length < 6) return Packet.FormatHex(payload);
        List<string> items = [];
        for (int i = 6; i + 2 <= payload.Length;)
        {
            byte id = payload[i++], size = payload[i++];
            if (i + size > payload.Length) break;
            string name = id switch { 0 => "厂商", 1 => "产品", 2 => "版本", _ => $"对象 {id}" };
            items.Add(name + " " + Encoding.ASCII.GetString(payload, i, size));
            i += size;
        }
        if (payload[3] == 255) items.Add($"下一对象 {payload[4]}");
        return string.Join("   ·   ", items);
    }
}
