using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

public sealed record DeviceTemplate(int Version, PollGroup[] Groups)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, MaxDepth = 12, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };

    public static DeviceTemplate WorkbenchDemo()
    {
        var sensor = PollGroup.Demo();
        return new(1, [
            sensor with { Name = "环境监测", Count = 3, Fields = [sensor.Fields[0] with { Watched = true }, sensor.Fields[1]] },
            new() { Name = "电机转速", Address = 3, Count = 1, Period = 200,
                Fields = [new() { Name = "转速", Unit = "rpm", Watched = true }] },
            new() { Name = "电源监测", Unit = 2, Function = 4, Address = 4, Count = 2, Period = 500,
                Fields = [new() { Name = "电压", Type = ValueTypeCode.Float32, Unit = "V", Watched = true }] },
            new() { Name = "开关量", Unit = 3, Function = 2, Count = 8,
                Fields = [new() { Name = "输入 2", Type = ValueTypeCode.Bool, Length = 1, Bit = 1, Watched = true }] }
        ]);
    }

    public void Validate()
    {
        if (Version != 1 || Groups == null || Groups.Length is < 1 or > 32 || Groups.Any(g => g == null))
            throw new ArgumentException("需要版本 1 的设备模板，包含 1 至 32 个读取组。");
        foreach (var group in Groups) group.Validate();
        if (Groups.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Groups.Length)
            throw new ArgumentException("读取组名称重复。");
        if (Groups.Sum(g => g.Fields.Length) > 512) throw new ArgumentException("每个模板最多 512 个字段。");
    }

    public static DeviceTemplate Load(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 4 * 1024 * 1024) throw new ArgumentException("模板文件应小于 4 MB。");
        var data = JsonSerializer.Deserialize<DeviceTemplate>(file, Options) ?? throw new ArgumentException("模板为空。");
        data.Validate();
        return data;
    }

    public void Save(string path)
    {
        Validate();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, Options);
        if (bytes.Length > 4 * 1024 * 1024) throw new ArgumentException("模板超过 4 MB。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
