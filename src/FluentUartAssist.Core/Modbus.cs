using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum ModbusMode { Rtu, Ascii, Tcp }

public sealed record ModbusRequest(ModbusMode Mode, byte Function, string Unit, string Address,
    string Argument, string Transaction = "1")
{
    public bool Write => Function is 5 or 6 or 15 or 16 or 22 or 23;

    internal static int Number(string text, string name, int min = 0, int max = 65535)
    {
        string s = text.Trim();
        bool hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!uint.TryParse(hex ? s[2..] : s, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out uint n) || n < min || n > max)
            throw new ArgumentException($"{name}须为 {min} 至 {max}，支持十进制或 0x 前缀。");
        return (int)n;
    }

    public byte[] Build() => Encode(Body());

    internal byte[] Body()
    {
        bool tcp = Mode == ModbusMode.Tcp;
        int unit = Number(Unit, tcp ? "单元 ID" : "从站地址", tcp || Write ? 0 : 1, tcp ? 255 : 247);
        int address = Number(Address, "起始地址");
        List<byte> frame = [(byte)unit, Function];
        void Word(int value) { frame.Add((byte)(value >> 8)); frame.Add((byte)value); }
        void Count(int n)
        {
            if (address + n > 65536) throw new ArgumentException("末尾地址超出 0xFFFF。");
            Word(n);
        }

        if (Function == 43)
            return [(byte)unit, 43, 14, (byte)Number(Argument, "标识读取类型", 1, 4), (byte)Number(Address, "对象 ID", 0, 255)];
        if (Function is 8 or 17 && tcp) throw new ArgumentException("08 和 11 仅支持串口。");
        if (Function == 17) return frame.ToArray();
        Word(address);
        switch (Function)
        {
            case 1 or 2 or 3 or 4:
                Count(Number(Argument, "读取数量", 1, Function <= 2 ? 2000 : 125));
                break;
            case 5:
                Word(Number(Argument, "线圈状态", 0, 1) == 1 ? 0xff00 : 0);
                break;
            case 6:
                Word(Number(Argument, "寄存器值"));
                break;
            case 8:
                if (address != 0) throw new ArgumentException("仅支持 08 的子功能 0000 回送测试。");
                Word(Number(Argument, "回送值"));
                break;
            case 22 or 23:
                var parts = Argument.Split([' ', ',', '，', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (Function == 22)
                {
                    if (parts.Length != 2) throw new ArgumentException("请填写 AND 和 OR 两个掩码。");
                    Word(Number(parts[0], "AND 掩码"));
                    Word(Number(parts[1], "OR 掩码"));
                }
                else
                {
                    if (parts.Length is < 3 or > 123) throw new ArgumentException("请填写读数量、写地址和 1 至 121 个写入值。");
                    Count(Number(parts[0], "读取数量", 1, 125));
                    int start = Number(parts[1], "写入地址"), length = parts.Length - 2;
                    if (start + length > 65536) throw new ArgumentException("写入末尾地址超出范围。");
                    Word(start);
                    Word(length);
                    frame.Add((byte)(length * 2));
                    foreach (string value in parts.Skip(2)) Word(Number(value, "写入值"));
                }
                break;
            case 15 or 16:
                bool coils = Function == 15;
                int limit = coils ? 1968 : 123;
                string[] values = Argument.Split([' ', ',', '，', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (values.Length < 1 || values.Length > limit) throw new ArgumentException($"请填写 1 至 {limit} 个值。");
                Count(values.Length);
                frame.Add((byte)(coils ? (values.Length + 7) / 8 : values.Length * 2));
                for (int i = 0; i < values.Length; i++)
                {
                    int value = Number(values[i], $"第 {i + 1} 个值", 0, coils ? 1 : 65535);
                    if (!coils) Word(value);
                    else
                    {
                        if (i % 8 == 0) frame.Add(0);
                        frame[^1] |= (byte)(value << (i % 8));
                    }
                }
                break;
            default: throw new ArgumentException("不支持的功能码。");
        }

        return frame.ToArray();
    }

    internal byte[] Encode(byte[] data)
    {
        switch (Mode)
        {
            case ModbusMode.Rtu:
                return [.. data, .. Checksums.Calculate(data, Checksum.Modbus)];
            case ModbusMode.Ascii:
                byte lrc = (byte)-Checksums.Calculate(data, Checksum.Sum8)[0];
                return Encoding.ASCII.GetBytes($":{Convert.ToHexString(data)}{lrc:X2}\r\n");
            case ModbusMode.Tcp:
                int tx = Number(Transaction, "事务 ID");
                return [(byte)(tx >> 8), (byte)tx, 0, 0, (byte)(data.Length >> 8), (byte)data.Length, .. data];
            default: throw new ArgumentException("不支持的协议。");
        }
    }
}
