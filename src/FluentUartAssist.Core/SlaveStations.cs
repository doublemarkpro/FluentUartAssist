using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

// Addresses are absolute, zero-based protocol addresses. Unset cells read as zero.
public sealed record SlaveArea(int Start, int Count, Dictionary<int, ushort> Values)
{
    [JsonIgnore] public int End => Start + Count - 1;
    public bool Contains(int address, int size) => size > 0 && address >= Start && address <= End - size + 1;
    internal ushort Get(int address) => Values.GetValueOrDefault(address);
    internal void Set(int address, ushort value)
    {
        if (value == 0) Values.Remove(address);
        else Values[address] = value;
    }

    public SlaveArea Resize(int start, int count)
    {
        var next = new SlaveArea(start, count, []);
        next.Validate(false);
        foreach (var (address, value) in Values)
            if (next.Contains(address, 1)) next.Set(address, value);
        return next;
    }

    internal void Validate(bool bits)
    {
        if (Start is < 0 or > 65535 || Count is < 1 or > 65536 || End > 65535 ||
            Values == null || Values.Any(p => !Contains(p.Key, 1) || bits && p.Value > 1))
            throw new ArgumentException("数据区地址应在 0 至 65535 内，数量至少为 1，位值只能是 0 或 1。");
    }
}

public sealed record SlaveStation(int Unit, string Name, SlaveArea[] Areas,
    bool Online = true, int Delay = 0, byte ExceptionCode = 0)
{
    public SlaveSignal[] Signals { get; init; } = [];
    public string Vendor { get; init; } = "FluentUartAssist";
    public string Product { get; init; } = "Virtual IO";
    public string Revision { get; init; } = "1.3";
    public int DropEvery { get; init; }
    public int CorruptEvery { get; init; }

    public static SlaveStation Create(int unit) => new(unit, $"设备 {unit}",
        Enumerable.Range(0, 4).Select(_ => new SlaveArea(0, 256, [])).ToArray());

    public void Validate()
    {
        if (Unit is < 1 or > 247 || string.IsNullOrWhiteSpace(Name) || Name.Length > 40 || Name.Any(char.IsControl))
            throw new ArgumentException("站号应为 1 至 247，名称为 1 至 40 字。");
        if (Delay is < 0 or > 60000 || ExceptionCode is not (0 or 1 or 2 or 3 or 4 or 6))
            throw new ArgumentException("响应延时应为 0 至 60000 ms，请检查异常码。");
        if (new[] { Vendor, Product, Revision }.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 48 || s.Any(c => c is < ' ' or > '~')))
            throw new ArgumentException("设备标识应为 1 至 48 个可打印 ASCII 字符。");
        if (Areas == null || Areas.Length != 4 || Areas.Any(a => a == null))
            throw new ArgumentException("每站需要四个数据区。");
        for (int i = 0; i < 4; i++) Areas[i].Validate(i < 2);
        if (Signals == null || Signals.Length > 256 || Signals.Any(s => s == null) ||
            Signals.DistinctBy(s => (s.Area, s.Address)).Count() != Signals.Length ||
            DropEvery is < 0 or > 1000000 || CorruptEvery is < 0 or > 1000000)
            throw new ArgumentException("每站最多 256 条动态规则，地址不能重复，故障间隔应为 0 至 1000000。");
        foreach (var signal in Signals) signal.Validate(this);
    }

    internal SlaveStation Copy() => this with { Signals = Signals.Select(s => s with { Samples = [..s.Samples] }).ToArray(), Areas = Areas.Select(a => a with { Values = new(a.Values) }).ToArray() };
    public override string ToString() => $"{Unit:D2}   {Name}" + (Online ? "" : "  ·  离线");
}

public sealed record SlaveProfile(int Version, SlaveStation[] Stations)
{
    private const int Limit = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 12, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };

    public static SlaveProfile Example()
    {
        var stations = Enumerable.Range(1, 3).Select(SlaveStation.Create).ToArray();
        foreach (var station in stations)
        {
            var a = station.Areas;
            a[0].Set(0, 1);
            a[1].Set(1, 1);
            a[2].Set(1, (ushort)(0x41CC + (station.Unit - 1) * 8)); // CDAB 25.5, 26.5, 27.5
            a[2].Set(2, (ushort)(550 + station.Unit * 5));
            a[2].Set(3, (ushort)(1400 + station.Unit * 100));
            a[2].Set(4, 0x4140);
            a[2].Set(6, 5);
            a[3].Set(4, 0x4140);
        }
        return new(1, stations);
    }

    public void Validate()
    {
        if (Version != 1 || Stations == null || Stations.Length is < 1 or > 247 || Stations.Any(s => s == null))
            throw new ArgumentException("需要版本 1 的从站模板，包含 1 至 247 个站。");
        foreach (var station in Stations) station.Validate();
        if (Stations.Select(s => s.Unit).Distinct().Count() != Stations.Length)
            throw new ArgumentException("站号不能重复。");
        if (Stations.Sum(s => s.Areas.Sum(a => a.Count)) > 1_000_000)
            throw new ArgumentException("全部数据区合计最多 100 万个地址。");
    }

    public static SlaveProfile Load(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > Limit) throw new ArgumentException("从站模板超过 16 MB。");
        var profile = JsonSerializer.Deserialize<SlaveProfile>(stream, Options) ?? throw new ArgumentException("从站模板为空。");
        profile.Validate();
        return profile;
    }

    public void Save(string file)
    {
        Validate();
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(this, Options);
        if (data.Length > Limit) throw new ArgumentException("从站模板超过 16 MB。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temp, data); File.Move(temp, file, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

public sealed partial class SlaveStations
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, SlaveStation> _stations;
    public SlaveStations(SlaveProfile profile)
    {
        profile.Validate();
        _stations = profile.Stations.ToDictionary(s => s.Unit, s => s.Copy());
    }

    public SlaveProfile Snapshot()
    {
        lock (_gate) return new(1, _stations.Values.OrderBy(s => s.Unit).Select(s => s.Copy()).ToArray());
    }

    public void SetOnline(int unit, bool online)
    {
        lock (_gate) _stations[unit] = _stations[unit] with { Online = online };
    }

    public ushort[] Read(int unit, int area, int start, int count)
    {
        lock (_gate)
        {
            var block = _stations[unit].Areas[area];
            if (!block.Contains(start, count)) throw new ArgumentException("超出当前数据区。");
            return Enumerable.Range(start, count).Select(block.Get).ToArray();
        }
    }

    // Local simulation is allowed to change inputs that the remote master can only read.
    public void Edit(int unit, int area, int start, ushort[] values)
    {
        lock (_gate)
        {
            var block = _stations[unit].Areas[area];
            if (!block.Contains(start, values.Length)) throw new ArgumentException("写入范围超出当前数据区。");
            if (area < 2 && values.Any(v => v > 1)) throw new ArgumentException("位值只能为 0 或 1。");
            for (int i = 0; i < values.Length; i++) block.Set(start + i, values[i]);
        }
    }
}
