namespace FluentUartAssist.Core;

public sealed record PollGroup
{
    public string Name { get; init; } = "设备 1";
    public int Unit { get; init; } = 1;
    public byte Function { get; init; } = 3;
    public int Address { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AddressView Addressing { get; init; }
    public string DisplayAddress(int offset) => RegisterAddress.Format(Address + offset, Function, Addressing);
    public int ParseAddress(string text) => RegisterAddress.Parse(text, Function, Addressing);
    public int Count { get; init; } = 8;
    public int Period { get; init; } = 1000;
    public int Timeout { get; init; } = 1000;
    public int Gap { get; init; }
    public int Retries { get; init; }
    public int FailureLimit { get; init; }
    public int ProbePeriod { get; init; } = 5000;
    public int Priority { get; init; } = 1;
    public bool Enabled { get; init; } = true;
    public PayloadField[] Fields { get; init; } = [];
    public static PollGroup Demo() => new()
    {
        Name = "传感器示例",
        Fields =
        [
            new() { Name = "温度", Type = ValueTypeCode.Float32, Order = "CDAB", Digits = 1, Unit = "°C" },
            new() { Name = "湿度", ByteOffset = 4, Scale = 0.1, Digits = 1, Unit = "%RH", High = 58 },
            new() { Name = "转速", ByteOffset = 6, Unit = "rpm" },
            new() { Name = "电压", Type = ValueTypeCode.Float32, ByteOffset = 8, Unit = "V" },
            new() { Name = "状态", Type = ValueTypeCode.BitField, ByteOffset = 12, Bits = 3, Labels = "运行,故障,远程" }
        ]
    };

    [System.Text.Json.Serialization.JsonIgnore] public bool Bits => Function < 3;
    [System.Text.Json.Serialization.JsonIgnore] public int PayloadLength => Bits ? (Count + 7) / 8 : Count * 2;
    [System.Text.Json.Serialization.JsonIgnore] public string Description => $"站 {Unit}   ·   {Function:X2}   ·   {DisplayAddress(0)} – {DisplayAddress(Count - 1)}   ·   {Period} ms";
    public ModbusRequest Read(ModbusMode mode) => new(mode, Function, Unit.ToString(), Address.ToString(), Count.ToString());

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 48 || Name.Any(char.IsControl))
            throw new ArgumentException("请输入 1 至 48 字的组名。");
        if (Function is < 1 or > 4) throw new ArgumentException("组功能码应为 01 至 04。");
        if (Period is < 50 or > 3600000 || Timeout is < 50 or > 60000)
            throw new ArgumentException("周期应为 50 至 3600000 ms，超时应为 50 至 60000 ms。");
        if (Gap is < 0 or > 60000 || Retries is < 0 or > 5 || Priority is < 0 or > 2)
            throw new ArgumentException("请求间隔应为 0 至 60000 ms，重试 0 至 5 次，优先级 0 至 2。");
        if (FailureLimit is < 0 or > 100 || ProbePeriod is < 100 or > 3600000)
            throw new ArgumentException("连续失败阈值应为 0 至 100，探测间隔 100 至 3600000 ms。");
        if (!Enum.IsDefined(Addressing)) throw new ArgumentException("地址格式无效。");
        Read(ModbusMode.Tcp).Build();
        if (Fields == null || Fields.Length > 128 || Fields.Any(f => f == null)) throw new ArgumentException("每组最多 128 个字段。");
        foreach (var field in Fields)
        {
            field.Validate(PayloadLength);
            if (Bits && field.Type is ValueTypeCode.Bool or ValueTypeCode.BitField)
            {
                // The last byte of a coil response can contain unused high bits.
                int width = field.Type == ValueTypeCode.Bool ? 1 : field.Bits;
                for (int i = field.Bit; i < field.Bit + width; i++)
                {
                    int b = field.Size - 1 - i / 8;
                    int source = field.Order.Length == 0 ? b : field.Order[b] - 'A';
                    if ((field.ByteOffset + source) * 8 + i % 8 >= Count)
                        throw new ArgumentException($"{field.Name} 超出了读取的位数。");
                }
            }
        }
        if (Fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Fields.Length)
            throw new ArgumentException("同一组内字段名不能重复。");
    }

    public static int Parse(string value, string name) => ModbusRequest.Number(value, name, 0, 3600000);

    public IEnumerable<RegisterRow> Rows(byte[] data)
    {
        if (data.Length != PayloadLength) throw new ArgumentException("数据长度不符。");
        for (int i = 0; i < Count; i++)
        {
            int n = Bits ? (data[i / 8] >> (i % 8)) & 1 : (data[i * 2] << 8) | data[i * 2 + 1];
            var address = Addressing == AddressView.Hex ? $"{DisplayAddress(i)}   ·   {Address + i}" : $"{DisplayAddress(i)}   ·   0x{Address + i:X4}";
            yield return new(address, Bits ? $"{i / 8}.{i % 8}" : $"{i * 2}",
                Bits ? $"{n}" : $"{n:X4}", $"{n}", Bits ? $"{n}" : $"{(short)n}", Bits ? $"{n}" : $"{n:B16}");
        }
    }
}

public sealed record RegisterRow(string Address, string Offset, string Hex, string Value, string Signed, string Binary);
