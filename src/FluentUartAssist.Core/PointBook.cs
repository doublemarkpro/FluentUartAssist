using System.Globalization;
using System.Text;
using System.Text.Json;
using ExcelDataReader;
using Microsoft.VisualBasic.FileIO;

namespace FluentUartAssist.Core;

public sealed record PointSeed(int Unit, int Area, int Address, ushort[] Values);

public sealed record PointBook(string Name, DeviceTemplate Master, PointSeed[] Seeds)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Any(char.IsControl) || Master == null ||
            Seeds == null || Seeds.Length > 512 || Seeds.Any(s => s == null || s.Values == null || s.Values.Length is < 1 or > 125))
            throw new ArgumentException("请检查模板名称及点表初值。");
        Master.Validate();
    }

    public SlaveProfile CreateSlave()
    {
        Validate();
        var units = Master.Groups.GroupBy(g => g.Unit).Select(group =>
        {
            var station = SlaveStation.Create(group.Key);
            foreach (var set in group.GroupBy(g => g.Function))
            {
                int start = set.Min(g => g.Address);
                int end = set.Max(g => g.Address + g.Count);
                station.Areas[set.Key - 1] = new(start, end - start, []);
            }
            return station;
        }).ToArray();
        var profile = new SlaveProfile(1, units);
        profile.Validate();
        foreach (var seed in Seeds)
        {
            var unit = units.SingleOrDefault(s => s.Unit == seed.Unit);
            if (unit == null || seed.Area is < 0 or > 3 || !unit.Areas[seed.Area].Contains(seed.Address, seed.Values.Length))
                throw new ArgumentException("初值超出数据区。");
            for (int i = 0; i < seed.Values.Length; i++) unit.Areas[seed.Area].Set(seed.Address + i, seed.Values[i]);
        }
        profile.Validate();
        return profile;
    }

    public static PointBook Load(string file)
    {
        if (new FileInfo(file).Length > 8 * 1024 * 1024) throw new InvalidDataException("点表文件上限为 8 MB。");
        string name = Path.GetFileNameWithoutExtension(file);
        string ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext == ".json")
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            var result = json.RootElement.TryGetProperty("Master", out _)
                ? json.Deserialize<PointBook>() : new PointBook(name, DeviceTemplate.Load(file), []);
            if (result == null) throw new InvalidDataException("设备模板为空。");
            result.Validate();
            return result;
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        List<string[]> rows = [];
        void Add(string[] row)
        {
            if (row.Length > 128 || row.Any(c => c.Length > 4096)) throw new InvalidDataException("列数或单元格内容超出限制。");
            if (row.All(string.IsNullOrWhiteSpace)) return;
            if (rows.Count > 512) throw new InvalidDataException("每张点表最多 512 个字段。");
            rows.Add(row.Select(s => s.Trim()).ToArray());
        }
        if (ext == ".csv")
        {
            var bytes = File.ReadAllBytes(file);
            string content;
            try { content = Charset.Utf8.EncodingFor(true).GetString(bytes); }
            catch (DecoderFallbackException) { content = Charset.Gbk.EncodingFor(true).GetString(bytes); }
            using var csv = new TextFieldParser(new StringReader(content.TrimStart('\uFEFF')));
            csv.SetDelimiters(",");
            while (!csv.EndOfData) Add(csv.ReadFields() ?? []);
        }
        else if (ext is ".xlsx" or ".xls")
        {
            using var stream = File.OpenRead(file);
            using var excel = ExcelReaderFactory.CreateReader(stream);
            if (excel.FieldCount > 128 || excel.RowCount > 10000) throw new InvalidDataException("请移除多余的空白行列。");
            while (excel.Read()) Add(Enumerable.Range(0, excel.FieldCount).Select(i =>
                Convert.ToString(excel.GetValue(i), CultureInfo.InvariantCulture) ?? "").ToArray());
        }
        else throw new InvalidDataException("请选择 CSV、XLSX、XLS 或 JSON。");
        return Parse(name, rows);
    }

    private sealed record Entry(int Unit, byte FC, int Address, string Group, PayloadField Field, int Period, string Seed, AddressView View);
    internal static PointBook Parse(string name, List<string[]> rows)
    {
        if (rows.Count < 2) throw new ArgumentException("需要表头和至少一个数据行。");
        List<Entry> entries = [];
        for (int i = 1; i < rows.Count; i++)
        {
            string Cell(params string[] aliases)
            {
                var index = Array.FindIndex(rows[0], c => aliases.Contains(c, StringComparer.OrdinalIgnoreCase));
                return index >= 0 && index < rows[i].Length ? rows[i][index] : "";
            }
            int Number(int fallback, params string[] aliases) => Cell(aliases) is { Length: > 0 } s ? PollGroup.Parse(s, aliases[0]) : fallback;
            double? Decimal(params string[] aliases) => Cell(aliases) is { Length: > 0 } s ?
                double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture) : null;
            try
            {
                int unit = Number(1, "站号", "从站地址", "Slave", "UnitId", "ID");
                byte fc = checked((byte)Number(3, "功能码", "FC", "Function"));
                if (fc is < 1 or > 4) throw new ArgumentException("功能码使用 01 至 04。");
                string plc = Cell("PLC", "PLC地址");
                var view = plc.Length > 0 ? AddressView.Plc : AddressView.Zero;
                int address = RegisterAddress.Parse(plc.Length > 0 ? plc : Cell("地址", "寄存器地址", "Address", "Offset"), fc, view);
                string type = Cell("类型", "数据类型", "Type", "DataType").ToUpperInvariant();
                var kind = type switch
                {
                    "" => fc < 3 ? ValueTypeCode.Bool : ValueTypeCode.UInt16,
                    "FLOAT" or "REAL" => ValueTypeCode.Float32, "DOUBLE" => ValueTypeCode.Float64,
                    "WORD" => ValueTypeCode.UInt16, "INT" => ValueTypeCode.Int16, "DWORD" => ValueTypeCode.UInt32,
                    "BIT" => ValueTypeCode.Bool,
                    _ => Enum.Parse<ValueTypeCode>(type, true)
                };
                if (fc < 3 && kind != ValueTypeCode.Bool) throw new ArgumentException("线圈和离散输入应使用 Bool。");
                var field = new PayloadField
                {
                    Name = Cell("名称", "字段", "字段名称", "点名", "Name"), Type = kind, Length = fc < 3 ? 1 : Number(2, "长度", "Length"),
                    Order = Cell("字节序", "Order", "ByteOrder").ToUpperInvariant(), Unit = Cell("单位", "Unit"),
                    Scale = Decimal("比例", "倍率", "Scale") ?? 1, Bias = Decimal("偏置", "Bias") ?? 0,
                    Expression = Cell("公式", "Expression"), Low = Decimal("下限", "Low"), High = Decimal("上限", "High"),
                    Digits = Number(-1, "小数位", "Digits"), Bit = Number(0, "位", "Bit"), Watched = true
                };
                field.Validate(250);
                entries.Add(new(unit, fc, address, Cell("分组", "组名", "Group"), field, Number(1000, "周期", "周期ms", "Period"),
                    Cell("初值", "初始值", "Value"), view));
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
            { throw new ArgumentException($"点表第 {i + 1} 行有误。{ex.Message}", ex); }
        }

        List<PollGroup> groups = [];
        List<PointSeed> seeds = [];
        foreach (var set in entries.GroupBy(p => (p.Unit, p.FC, p.Group, p.Period, p.View)))
        {
            var sorted = set.OrderBy(p => p.Address).ToArray();
            for (int i = 0; i < sorted.Length;)
            {
                var first = sorted[i];
                bool bits = first.FC < 3;
                int start = first.Address, end = start;
                List<PayloadField> fields = [];
                while (i < sorted.Length && fields.Count < 128)
                {
                    var p = sorted[i];
                    int stop = p.Address + (bits ? 1 : (p.Field.Size + 1) / 2);
                    if (stop - start > (bits ? 2000 : 125)) break;
                    int offset = p.Address - start;
                    fields.Add(p.Field with { ByteOffset = bits ? offset / 8 : offset * 2, Bit = bits ? offset % 8 : p.Field.Bit });
                    if (p.Seed.Length > 0)
                    {
                        ushort[] raw;
                        if (bits) raw = [(ushort)ModbusRequest.Number(p.Seed, "位初值", 0, 1)];
                        else
                        {
                            var cmd = RegisterWriter.Prepare(new() { Count = 4, Function = 3, Unit = 1 }, p.Field, p.Seed, "", ModbusMode.Rtu);
                            raw = cmd.Argument.Split(' ').Select(s => (ushort)PollGroup.Parse(s, "初值")).ToArray();
                        }
                        seeds.Add(new(p.Unit, p.FC - 1, p.Address, raw));
                    }
                    end = Math.Max(end, stop);
                    i++;
                }
                string label = first.Group.Length > 0 ? first.Group : $"站 {first.Unit} · {first.FC:D2}";
                string groupName = label;
                for (int n = 2; groups.Any(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase)); n++) groupName = $"{label} ({n})";
                groups.Add(new() { Unit = first.Unit, Name = groupName, Address = start, Count = end - start, Function = first.FC,
                    Addressing = first.View, Period = first.Period, Fields = fields.ToArray() });
            }
        }
        var book = new PointBook(name, new(1, groups.ToArray()), seeds.ToArray());
        book.Validate();
        return book;
    }
}
