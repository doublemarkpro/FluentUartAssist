using System.IO.Compression;

namespace FluentUartAssist.Core;

/// <summary>Searchable metadata only, extracted from https://link.lyiot.cn/targets.json.</summary>
public sealed record LyLinkAlgorithmCatalog(string Id, string Name, string Vendor, string Series,
    uint Address, uint Capacity, string Devices)
{
    static readonly Lazy<LyLinkAlgorithmCatalog[]> Index = new(Load);
    public static int Count => Index.Value.Length;

    static LyLinkAlgorithmCatalog[] Load()
    {
        using var resource = typeof(LyLinkAlgorithmCatalog).Assembly.GetManifestResourceStream("LyLinkTargets.tsv.gz")!;
        using var compressed = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(compressed);
        var rows = new List<LyLinkAlgorithmCatalog>();
        while (reader.ReadLine() is string line)
        {
            var f = line.Split('\t');
            rows.Add(new(f[0], f[1], f[2], f[3], uint.Parse(f[4]), uint.Parse(f[5]), f[6]));
        }
        return rows.ToArray();
    }

    public static LyLinkAlgorithmCatalog[] Search(string query, out bool family)
    {
        string[] terms = query.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var results = Index.Value.Where(r => terms.All(q => r.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Vendor.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            r.Devices.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Series.Contains(q, StringComparison.OrdinalIgnoreCase))).ToArray();
        family = results.Length == 0 && terms.Length == 1 && terms[0].Length >= 8;
        if (family)
            results = Index.Value.Where(r => r.Devices.Split(' ').Any(d => d.Length >= 6 &&
                terms[0].StartsWith(d, StringComparison.OrdinalIgnoreCase))).ToArray();
        return results.OrderByDescending(r => r.Id.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => query.StartsWith("STM32", StringComparison.OrdinalIgnoreCase) &&
                (r.Vendor == "ST" || r.Vendor.StartsWith("STMicro", StringComparison.OrdinalIgnoreCase))).ToArray();
    }
}
