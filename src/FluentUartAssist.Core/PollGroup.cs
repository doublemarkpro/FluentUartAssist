namespace FluentUartAssist.Core;

public sealed record PollGroup
{
    public string Name { get; init; } = "设备 1";
    public int Unit { get; init; } = 1;
    public byte Function { get; init; } = 3;
    public int Address { get; init; }
    public int Count { get; init; } = 8;
    public int Period { get; init; } = 1000;
    public int Timeout { get; init; } = 1000;
    public bool Enabled { get; init; } = true;
    public bool Bits => Function < 3;
    public int PayloadLength => Bits ? (Count + 7) / 8 : Count * 2;
    public string Description => $"站 {Unit}   ·   {Function:X2}   ·   {Address} – {Address + Count - 1}   ·   {Period} ms";
    public ModbusRequest Read(ModbusMode mode) => new(mode, Function, Unit.ToString(), Address.ToString(), Count.ToString());

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 48 || Name.Any(char.IsControl))
            throw new ArgumentException("请输入 1 至 48 字的组名。");
        if (Function is < 1 or > 4) throw new ArgumentException("组功能码应为 01 至 04。");
        if (Period is < 50 or > 3600000 || Timeout is < 50 or > 60000)
            throw new ArgumentException("周期应为 50 至 3600000 ms，超时应为 50 至 60000 ms。");
        Read(ModbusMode.Tcp).Build();
    }

    public static int Parse(string value, string name) => ModbusRequest.Number(value, name, 0, 3600000);

    public IEnumerable<RegisterRow> Rows(byte[] data)
    {
        if (data.Length != PayloadLength) throw new ArgumentException("数据长度不符。");
        for (int i = 0; i < Count; i++)
        {
            int n = Bits ? (data[i / 8] >> (i % 8)) & 1 : (data[i * 2] << 8) | data[i * 2 + 1];
            yield return new($"{Address + i}   ·   0x{Address + i:X4}", Bits ? $"{i / 8}.{i % 8}" : $"{i * 2}",
                Bits ? $"{n}" : $"{n:X4}", $"{n}", Bits ? $"{n}" : $"{(short)n}", Bits ? $"{n}" : $"{n:B16}");
        }
    }
}

public sealed record RegisterRow(string Address, string Offset, string Hex, string Value, string Signed, string Binary);
