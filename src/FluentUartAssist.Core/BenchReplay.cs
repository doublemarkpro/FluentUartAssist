using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum BenchSource { Serial, Network, Logic, Power }

// One translation per clock. Both PC streams use the same epoch unless manually offset.
public sealed record BenchAlignment(double SerialMs = 0, double NetworkMs = 0, double LogicMs = 0, double PowerSeconds = 0)
{
    public double Origin(BenchSource source) => source switch
    {
        BenchSource.Serial => SerialMs, BenchSource.Network => NetworkMs,
        BenchSource.Logic => LogicMs, BenchSource.Power => PowerSeconds * 1000,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };
    public double Common(BenchSource source, double localMs) => localMs - Origin(source);
    public double Local(BenchSource source, double commonMs) => commonMs + Origin(source);

    public void Validate()
    {
        foreach (var source in Enum.GetValues<BenchSource>())
            if (Origin(source) is not (>= 0 and <= 315576000000))
                throw new InvalidDataException("同步参考时间无效。");
    }

    public long? Sample(double ms, long rate, long count)
    {
        double value = Local(BenchSource.Logic, ms) * rate / 1000;
        return value >= 0 && value < count ? Math.Min(count - 1, (long)Math.Floor(value + 1e-7)) : null;
    }

    public int? Position(double ms, double interval, int count)
    {
        double value = Local(BenchSource.Power, ms) / (interval * 1000);
        return value >= 0 && value <= count - 1 + 1e-8 ? (int)Math.Round(value) : null;
    }
}

public sealed record BenchEvent(long UtcTicks, BenchSource Source, Direction? Direction, string Endpoint, byte[] Bytes, string Note = "")
{
    public static BenchEvent From(TrafficEntry row) => new(row.Time.ToUniversalTime().Ticks, BenchSource.Serial,
        row.Direction, "", row.Bytes);
    public static BenchEvent From(NetworkEvent row) => new(row.Time.ToUniversalTime().Ticks, BenchSource.Network,
        row.Direction, row.Endpoint, row.Bytes, row.Status);
    public long Cost => 64L + Bytes.Length + 3L * (Endpoint.Length + Note.Length);
    public string Channel => Source == BenchSource.Serial ? "串口" : "网络";

    public string Format(int mode, int max = 65536)
    {
        if (Bytes.Length == 0) return Note;
        int length = Math.Min(max, Bytes.Length);
        string content = mode == 2 ? Packet.FormatHex(Bytes.AsSpan(0, length).ToArray())
            : (mode == 1 ? Charset.Gbk : Charset.Utf8).EncodingFor().GetString(Bytes, 0, length)
                .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0");
        return content + (length < Bytes.Length ? "…" : "");
    }

    public bool Matches(string query, int mode)
    {
        if (query.Length == 0 || Endpoint.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Note.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        return Format(mode == 2 ? 0 : mode, int.MaxValue).Contains(query, StringComparison.OrdinalIgnoreCase)
            || Format(2, int.MaxValue).Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record ReplayPoint(double Ms, BenchEvent Entry)
{
    public static int LowerBound(ReplayPoint[] rows, double ms)
    {
        int lo = 0, hi = rows.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (rows[mid].Ms < ms) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}

public sealed class BenchReplay
{
    public const int MaxRecords = 200_000;
    public const int MaxBytes = 64 * 1024 * 1024;
    private const int Magic = 0x314C4246; // FBL1
    public BenchEvent[] Events { get; }
    public long Epoch { get; }
    public double Duration => Events.Length == 0 ? 0 : Elapsed(Events[^1]);
    public double Elapsed(BenchEvent row) => (row.UtcTicks - Epoch) / 10000d;

    public BenchReplay(IEnumerable<BenchEvent> events, long? epoch = null)
    {
        var rows = new List<BenchEvent>();
        long cost = 0;
        foreach (var row in events)
        {
            if (rows.Count == MaxRecords || (cost += row.Cost) > MaxBytes)
                throw new InvalidDataException("联合日志超过 20 万条或 64 MiB，请分段打开。");
            if (row.UtcTicks < 0 || row.UtcTicks > DateTime.MaxValue.Ticks ||
                row.Source is not (BenchSource.Serial or BenchSource.Network) ||
                row.Direction.HasValue && !Enum.IsDefined(row.Direction.Value) ||
                row.Endpoint.Length > 65536 || row.Note.Length > 65536)
                throw new InvalidDataException("日志时间、来源或报文信息无效。");
            rows.Add(row);
        }
        Events = rows.OrderBy(e => e.UtcTicks).ToArray();
        Epoch = epoch ?? (Events.Length == 0 ? 0 : Events[0].UtcTicks);
    }

    public ReplayPoint[] Map(BenchAlignment alignment)
    {
        alignment.Validate();
        return Events.Select(e => new ReplayPoint(alignment.Common(e.Source, Elapsed(e)), e))
            .OrderBy(e => e.Ms).ToArray();
    }

    public void Save(string path, bool overwrite = true)
    {
        if (!path.EndsWith(".fblog", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("请选择 .fblog 文件。");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                writer.Write(Magic);
                writer.Write(Events.Length);
                foreach (var e in Events)
                {
                    writer.Write(e.UtcTicks);
                    writer.Write((byte)e.Source);
                    writer.Write(e.Direction == null ? byte.MaxValue : (byte)e.Direction);
                    writer.Write(e.Endpoint);
                    writer.Write(e.Note);
                    writer.Write(e.Bytes.Length);
                    writer.Write(e.Bytes);
                }
            }
            File.Move(temp, path, overwrite);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static BenchReplay Read(string path)
    {
        using var file = File.OpenRead(path);
        using var r = new BinaryReader(file, new UTF8Encoding(false, true));
        if (file.Length > MaxBytes || r.ReadInt32() != Magic) throw new InvalidDataException("无法识别联合日志。");
        int count = r.ReadInt32();
        if (count is < 0 or > MaxRecords)
            throw new InvalidDataException("不支持的联合日志或文件过大。");
        IEnumerable<BenchEvent> Rows()
        {
            for (int i = 0; i < count; i++)
            {
                long ticks = r.ReadInt64();
                var source = (BenchSource)r.ReadByte();
                byte tag = r.ReadByte();
                string endpoint = r.ReadString(), note = r.ReadString();
                int length = r.ReadInt32();
                if (length < 0 || length > file.Length - file.Position) throw new InvalidDataException("记录长度无效。");
                yield return new(ticks, source, tag == 255 ? null : (Direction)tag, endpoint, r.ReadBytes(length), note);
            }
        }
        var result = new BenchReplay(Rows());
        if (file.Position != file.Length) throw new InvalidDataException("联合日志含有多余数据。");
        return result;
    }

    // Text exports escape control characters without escaping backslashes. Preserve the display text verbatim.
    public static BenchReplay Import(string path, bool hex)
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxBytes) throw new InvalidDataException("文件超过 64 MiB。");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        IEnumerable<BenchEvent> Lines()
        {
            int n = 0;
            while (reader.ReadLine() is { } line)
            {
                n++;
                var parts = line.Split('\t', 3);
                if (parts.Length != 3 || !DateTime.TryParseExact(parts[0], "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time) || parts[1] is not ("RX" or "TX"))
                    throw new InvalidDataException($"第 {n} 行缺少时间戳或 RX/TX 方向。");
                byte[] bytes;
                try { bytes = hex ? Convert.FromHexString(parts[2].Replace(" ", "")) : []; }
                catch (FormatException) { throw new InvalidDataException($"第 {n} 行不是有效的 HEX 数据。"); }
                yield return new(time.ToUniversalTime().Ticks, BenchSource.Serial, parts[1] == "RX" ? Direction.RX : Direction.TX,
                    "", bytes, hex ? "" : parts[2]);
            }
        }
        return new(Lines());
    }
}
