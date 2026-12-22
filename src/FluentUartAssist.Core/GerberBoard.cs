using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public enum GerberKind
{
    TopSilk, TopMask, TopCopper, BottomCopper, BottomMask, BottomSilk,
    Drill, Outline, Inner, TopPaste, BottomPaste, VCut, TopMark, BottomMark, Other
}

public readonly record struct PcbPoint(double X, double Y)
{
    public static PcbPoint operator +(PcbPoint a, PcbPoint b) => new(a.X + b.X, a.Y + b.Y);
    public static PcbPoint operator -(PcbPoint a, PcbPoint b) => new(a.X - b.X, a.Y - b.Y);
    public static PcbPoint operator *(PcbPoint a, double scale) => new(a.X * scale, a.Y * scale);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public PcbPoint Rotate(double degrees)
    {
        var (s, c) = Math.SinCos(degrees * Math.PI / 180);
        return new(X * c - Y * s, X * s + Y * c);
    }
}

public readonly record struct PcbBounds(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public PcbPoint Center => new((Left + Right) / 2, (Bottom + Top) / 2);
    public PcbBounds Extend(PcbPoint p, double r = 0) =>
        new(Math.Min(Left, p.X - r), Math.Min(Bottom, p.Y - r), Math.Max(Right, p.X + r), Math.Max(Top, p.Y + r));
    public PcbBounds Union(PcbBounds b) => Extend(new(b.Left, b.Bottom)).Extend(new(b.Right, b.Top));
    internal static PcbBounds Empty => new(double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
}

// All drawing coordinates are in mm, Y up. Width zero denotes a filled polygon.
// A clear primitive cuts only its aperture. A clear mark cuts the accumulated layer.
public sealed record PcbShape(PcbPoint[] Points, double Width = 0, bool Clear = false);
public sealed record PcbMark(PcbPoint Origin, PcbShape[] Shapes, bool Clear = false, bool Flash = false);

public sealed class GerberLayer
{
    public string FileName { get; }
    public GerberKind Kind { get; }
    public string Code { get; }
    public List<PcbMark> Marks { get; } = [];
    public List<PcbPoint> Anchors { get; } = [];
    public PcbPoint[][] Contours { get; internal set; } = [];
    public PcbBounds Bounds { get; private set; } = PcbBounds.Empty;
    public List<string> Warnings { get; } = [];
    public string Title => Kind switch
    {
        GerberKind.TopSilk => "顶层丝印", GerberKind.BottomSilk => "底层丝印",
        GerberKind.TopMask => "顶层阻焊", GerberKind.BottomMask => "底层阻焊",
        GerberKind.TopCopper => "顶层铜箔", GerberKind.BottomCopper => "底层铜箔",
        GerberKind.TopPaste => "顶层锡膏", GerberKind.BottomPaste => "底层锡膏",
        GerberKind.Inner => "内层铜箔", GerberKind.Drill => "钻孔", GerberKind.Outline => "板框",
        GerberKind.VCut => "V 槽加工图", GerberKind.TopMark => "顶层标记", GerberKind.BottomMark => "底层标记",
        _ => "其他图层"
    };

    internal GerberLayer(string name, GerberKind kind, string code = "")
    {
        FileName = name;
        Kind = kind;
        string extension = Path.GetExtension(name).TrimStart('.');
        Code = (code.Length > 0 ? code : extension.Length > 0 ? extension : Path.GetFileName(name)).ToUpperInvariant();
    }

    internal void Add(PcbMark mark, GerberBudget budget)
    {
        budget.Spend(1);
        foreach (var shape in mark.Shapes)
        {
            budget.Spend(shape.Points.Length);
            if (shape.Points.Length == 0 || !(shape.Width >= 0 && shape.Width < 100_000))
                throw new InvalidDataException("无效的光圈尺寸。");
            foreach (var p in shape.Points)
            {
                var q = p + mark.Origin;
                if (!(Math.Abs(q.X) < 1_000_000 && Math.Abs(q.Y) < 1_000_000))
                    throw new InvalidDataException("坐标超出范围。");
                Bounds = Bounds.Extend(q, Kind == GerberKind.Outline ? 0 : shape.Width / 2);
            }
        }
        Marks.Add(mark);
        if (mark.Clear) return;
        if (mark.Flash) Anchors.Add(mark.Origin);
        else if (Kind is GerberKind.Outline or GerberKind.Drill)
        {
            var points = mark.Shapes[0].Points;
            Anchors.Add(points[0] + mark.Origin);
            Anchors.Add(points[^1] + mark.Origin);
        }
    }
}

internal sealed class GerberBudget(CancellationToken token)
{
    private int _left = 5_000_000;
    internal bool Exceeded => _left < 0;
    internal void Spend(int n)
    {
        token.ThrowIfCancellationRequested();
        if ((_left -= n) < 0) throw new InvalidDataException("图形过于复杂，请分批打开。");
    }
}

public sealed record GerberBoard(string Name, GerberLayer[] Layers, string[] Warnings)
{
    public PcbBounds Bounds => Layers.Select(l => l.Bounds).Aggregate((a, b) => a.Union(b));
    public PcbBounds? Profile => Layers.FirstOrDefault(l => l.Kind == GerberKind.Outline)?.Bounds;
    private const int MaxFile = 32 * 1024 * 1024, MaxTotal = 96 * 1024 * 1024;

    public static GerberBoard Open(IReadOnlyList<string> paths, CancellationToken token = default)
    {
        if (paths.Count is 0 or > 128) throw new InvalidDataException("请选择 1 至 128 个文件。");
        var layers = new List<GerberLayer>();
        var messages = new List<string>();
        var budget = new GerberBudget(token);
        long total = 0;
        int entries = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Read(Path.GetFileName(path), stream.Length, () => stream, false);
                continue;
            }
            if (stream.Length > MaxTotal) throw new InvalidDataException("ZIP 超过 96 MB。");
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (++entries > 2048) throw new InvalidDataException("压缩包条目过多。");
                if (entry.Name.Length == 0 || entry.FullName.StartsWith("__MACOSX/") ||
                    entry.Name.StartsWith("._") || entry.Length == 0) continue;
                Read(entry.FullName, entry.Length, entry.Open, true);
            }
        }
        if (layers.Count == 0) throw new InvalidDataException(messages.FirstOrDefault() ?? "未找到可绘制的 Gerber 或 Excellon 图层。");
        return new(paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{paths.Count} 个文件",
            layers.OrderBy(l => l.Kind).ToArray(), messages.ToArray());

        void Read(string name, long length, Func<Stream> open, bool archived)
        {
            token.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (archived && ext is ".pdf" or ".png" or ".jpg" or ".jpeg" or ".svg" or ".zip" or ".gbrjob" or ".ipc" or ".dxf" or ".csv" or ".tgz" or ".ddw" or ".json" or ".7z" or ".gz") return;
            if (length > MaxFile || (total += length) > MaxTotal || layers.Count >= 128)
                throw new InvalidDataException("最多载入 128 层，单文件 32 MB，解压合计 96 MB。");
            try
            {
                // Never extract archive paths. Bound actual reads even for a forged ZIP length.
                using var input = open();
                byte[] bytes = new byte[(int)length];
                input.ReadExactly(bytes);
                if (input.ReadByte() != -1) throw new InvalidDataException("ZIP 条目长度不一致。");
                if (archived && bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).Contains((byte)0)) return;
                var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
                // JLCCAM can output its drill plot as Gerber, even when named DRL.
                bool gerber = text.Contains("%FS", StringComparison.OrdinalIgnoreCase) || text.Contains("%AD", StringComparison.OrdinalIgnoreCase);
                bool drill = !gerber && (text.StartsWith("M48", StringComparison.OrdinalIgnoreCase) ||
                    ext is ".drl" or ".xln" or ".exc" or ".nc" || text.Contains("\nM48", StringComparison.OrdinalIgnoreCase));
                if (!drill && !gerber)
                {
                    if (archived && ext is not (".gbr" or ".ger" or ".grb") && Identify(name, "") == GerberKind.Other) return;
                    throw new InvalidDataException("缺少 Gerber 格式或光圈定义。");
                }
                string code = "";
                var kind = drill ? GerberKind.Drill : Identify(name, text, out code);
                var layer = new GerberLayer(name, kind, code);
                if (drill) Excellon.Read(text, layer, budget);
                else new GerberParser(layer, budget).Parse(text);
                if (layer.Marks.Count == 0) throw new InvalidDataException("空图层，已跳过。");
                if (layer.Kind == GerberKind.Outline)
                {
                    var paths = layer.Marks.Where(m => !m.Flash && !m.Clear && m.Shapes.Length == 1)
                        .Select(m => (m.Shapes[0].Points.Select(p => p + m.Origin).ToArray(), m.Shapes[0].Width));
                    var contours = PcbContours.Trace(paths, token);
                    if (contours == null) layer.Warnings.Add("板框过于复杂，已保留原始图形并跳过阻焊合成。");
                    layer.Contours = contours ?? [];
                }
                layers.Add(layer);
                messages.AddRange(layer.Warnings.Distinct().Select(w => name + " · " + w));
            }
            catch (Exception ex) when (!budget.Exceeded && ex is IOException or InvalidDataException or FormatException or OverflowException or NotSupportedException)
            {
                messages.Add(name + " · " + ex.Message);
            }
        }
    }

    internal static GerberKind Identify(string name, string text) => Identify(name, text, out _);

    private static GerberKind Identify(string name, string text, out string code)
    {
        code = "";
        string file = Path.GetFileName(name).ToLowerInvariant();
        string attr = Regex.Match(text, @"(?i)TF\.FileFunction,([^*%\r\n]+)").Groups[1].Value.ToLowerInvariant();
        var a = attr.Split(',');
        bool bot = a.Contains("bot") || a.Contains("bottom");
        GerberKind? kind = a[0] switch
        {
            "copper" when a.Contains("inr") => GerberKind.Inner,
            "copper" => bot ? GerberKind.BottomCopper : GerberKind.TopCopper,
            "legend" => bot ? GerberKind.BottomSilk : GerberKind.TopSilk,
            "soldermask" => bot ? GerberKind.BottomMask : GerberKind.TopMask,
            "paste" => bot ? GerberKind.BottomPaste : GerberKind.TopPaste,
            "plated" or "nonplated" or "drill" => GerberKind.Drill,
            "profile" => GerberKind.Outline,
            _ => null
        };
        if (kind.HasValue)
        {
            if (kind == GerberKind.Inner && a.Length > 1 && Regex.IsMatch(a[1], @"^l\d+$")) code = a[1];
            return kind.Value;
        }
        // A CAM output directory can contain just tl, to, l2, etc., without extensions.
        // A layer comment also survives renaming the plot to an arbitrary .gbr file.
        string header = Regex.Match(text[..Math.Min(text.Length, 4096)],
            @"(?i)G0?4\s+(?:--\s*)?layer\s*:\s*([a-z0-9_-]+)\s*\*").Groups[1].Value.ToLowerInvariant();
        foreach (string token in new[] { header, file, Path.GetExtension(file).TrimStart('.'), Path.GetFileNameWithoutExtension(file) })
        {
            GerberKind? cam = token switch
            {
                "tl" or "gtl" => GerberKind.TopCopper, "bl" or "gbl" => GerberKind.BottomCopper,
                "to" or "gto" => GerberKind.TopSilk, "bo" or "gbo" => GerberKind.BottomSilk,
                "ts" or "gts" => GerberKind.TopMask, "bs" or "gbs" => GerberKind.BottomMask,
                "tp" or "gtp" => GerberKind.TopPaste, "bp" or "gbp" => GerberKind.BottomPaste,
                "ko" or "gko" or "gm1" => GerberKind.Outline, "drl" or "pth" or "npth" => GerberKind.Drill,
                "vcut" or "v-cut" or "v_cut" => GerberKind.VCut,
                "qrt" => GerberKind.TopMark, "qrb" => GerberKind.BottomMark,
                _ when Regex.IsMatch(token, @"^l[1-9]\d?$") => GerberKind.Inner,
                _ => null
            };
            if (cam.HasValue) { code = token; return cam.Value; }
        }
        if (Regex.IsMatch(file, @"\.(g\d+|g[lp]\d+)$|in\d+[_\-.]cu|inner\d*layer")) return GerberKind.Inner;
        if (Regex.IsMatch(file, @"edge[._-]?cuts|outline|boardshape|profile|\.g(ko|ml|m1|m|dim)$") ||
            Regex.IsMatch(file, @"(?:^|[ ._-])(?:mechanical[ _-]?0?1|keep[ _-]?out(?:[ _-]?layer)?|机械层\s*1|禁止布线层?)(?:\.(?:gbr|ger|grb))?$"))
            return GerberKind.Outline;
        bot = Regex.IsMatch(file, @"bottom|bot[._-]|(^|[._-])b[._-]|\.(gb[olsp]|sol|sts)$");
        if (Regex.IsMatch(file, @"silk|legend|\.(g[bt]o|plc|pls)$")) return bot || file.EndsWith(".pls") ? GerberKind.BottomSilk : GerberKind.TopSilk;
        if (Regex.IsMatch(file, @"paste|\.(g[bt]p|crc|crs)$")) return bot || file.EndsWith(".crs") ? GerberKind.BottomPaste : GerberKind.TopPaste;
        if (Regex.IsMatch(file, @"mask|\.(g[bt]s|stc|sts)$")) return bot ? GerberKind.BottomMask : GerberKind.TopMask;
        if (Regex.IsMatch(file, @"copper|(^|[._-])[fb][._-]cu[._-]|(top|bottom)layer|\.(g[bt]l|cmp|sol|top|bot)$"))
            return bot || file.EndsWith(".bot") ? GerberKind.BottomCopper : GerberKind.TopCopper;
        return GerberKind.Other;
    }
}
