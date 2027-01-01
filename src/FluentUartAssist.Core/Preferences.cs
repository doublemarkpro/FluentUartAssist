using System.Text;
using System.Text.Json;

namespace FluentUartAssist.Core;

public enum Charset { Utf8, Gbk, Gb2312, Ascii }

public static class Charsets
{
    public static string[] Labels => ["UTF-8", "GBK", "GB2312", "ASCII"];
    private static readonly Encoding Gb2312 = CodePagesEncodingProvider.Instance.GetEncoding(20936)!;
    private static readonly Encoding StrictGb2312 = CodePagesEncodingProvider.Instance.GetEncoding(20936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    private static readonly Encoding StrictAscii = Encoding.GetEncoding(20127,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
    private static readonly Encoding StrictGbk = CodePagesEncodingProvider.Instance.GetEncoding(936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    public static Encoding EncodingFor(this Charset charset, bool strict = false) => charset switch
    {
        Charset.Gbk => strict ? StrictGbk : Gbk,
        Charset.Gb2312 => strict ? StrictGb2312 : Gb2312,
        Charset.Ascii => strict ? StrictAscii : Encoding.ASCII,
        _ => strict ? StrictUtf8 : Encoding.UTF8
    };
}

public sealed record Preferences
{
    public string SessionName { get; init; } = "";
    public PortOptions Port { get; init; } = new("");
    public Charset Receive { get; init; }
    public Charset Send { get; init; }
    public bool HexView { get; init; }
    public string CaptureFolder { get; init; } = "";
    public string LogicFolder { get; init; } = "";
    public bool CleanStreamAfterSave { get; init; }
    public CaptureRetention Retention { get; init; } = new();
    public DslSizeReference? LastDslSize { get; init; }
    public SamplingSettings? Sampling { get; init; }
    public Dictionary<int, string>? SamplingNames { get; init; }
    public DecoderSettings? Decoders { get; init; }
    public CaptureFormat CaptureMode { get; init; }
    public TerminalStyle Terminal { get; init; } = new();
    public bool Timestamp { get; init; } = true;
    public int Theme { get; init; }
    public bool IconOnly { get; init; }
    public string PageOrder { get; init; } = "";
    public int ToolWidth { get; init; } = 380;
    public string ToolOrder { get; init; } = "";
    public string HiddenTools { get; init; } = "";
    public LineEnding TextEnding { get; init; }

    public string[] OrderedPages(string[] defaults)
    {
        // Keep saved positions, ignore removed pages and insert new tools before the footer.
        var remaining = new HashSet<string>(defaults, StringComparer.Ordinal);
        var order = (PageOrder ?? "").Split(',', StringSplitOptions.TrimEntries)
            .Where(remaining.Remove).ToList();
        if (order.Contains("NavNetwork") && remaining.Remove("NavBluetooth"))
            order.Insert(order.IndexOf("NavNetwork") + 1, "NavBluetooth");
        if (order.Contains("NavFlash") && remaining.Remove("NavLyLink"))
        {
            // Even if the user moved Flash to the footer, keep both pinned rows there.
            int footer = order.Count > 2 ? order.Count - 2 : order.Count;
            order.Insert(Math.Min(order.IndexOf("NavFlash") + 1, footer), "NavLyLink");
        }
        int insertAt = order.Count > 2 ? order.Count - 2 : order.Count;
        order.InsertRange(insertAt, defaults.Where(remaining.Contains));
        return order.ToArray();
    }

    public static Preferences Load(string path)
    {
        try
        {
            var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path));
            if (p?.Port is not { PortName: not null, BaudRate: > 0, DataBits: >= 5 and <= 8 } port ||
                !Enum.IsDefined(port.StopBits) || port.StopBits == System.IO.Ports.StopBits.None ||
                !Enum.IsDefined(port.Parity) || !Enum.IsDefined(port.Handshake) || !Enum.IsDefined(p.TextEnding) ||
                !Enum.IsDefined(p.Send) || !Enum.IsDefined(p.Receive) || p.Theme is < 0 or > 2) return new();
            string name = p.SessionName?.Trim() ?? "";
            return p with
            {
                SessionName = name.Length <= 24 && !name.Any(char.IsControl) ? name : "",
                SamplingNames = p.SamplingNames?.Where(pair => pair.Key is >= 0 and < 16 &&
                    pair.Value is { Length: > 0 and <= 64 } && !string.IsNullOrWhiteSpace(pair.Value) &&
                    !pair.Value.Any(char.IsControl)).ToDictionary(),
                CaptureFolder = Path.IsPathFullyQualified(p.CaptureFolder.AsSpan()) ? p.CaptureFolder : "",
                LogicFolder = Path.IsPathFullyQualified(p.LogicFolder.AsSpan()) ? p.LogicFolder : "",
                Retention = p.Retention is { Valid: true } ? p.Retention : new(),
                CaptureMode = Enum.IsDefined(p.CaptureMode) ? p.CaptureMode : CaptureFormat.Text,
                Terminal = p.Terminal?.Validated() ?? new()
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
}

public static class LocalFiles
{
    public static string PathFor(string name) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentUartAssist", name);

    public static void Save<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
