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
