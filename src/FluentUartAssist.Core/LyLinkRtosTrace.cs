using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkRtosUsage(uint Id, string Name, long TimeUs, int Intervals);

/// <summary>A half-open interval in one monotonic time segment. Unknown time stays in the denominator.</summary>
public sealed record LyLinkRtosWindow(long Segment, long FirstUs, long LastUs, long StartUs, long EndUs,
    LyLinkRtosInterval[] Rows, LyLinkRtosUsage[] Tasks, long UnknownUs)
{
    public long WidthUs => EndUs - StartUs;

    public static LyLinkRtosWindow Create(IReadOnlyList<LyLinkRtosInterval> source, long segment = 0,
        long widthUs = 0, long? positionUs = null)
    {
        if (source.Count == 0) throw new ArgumentException("暂无完整调度区间。", nameof(source));
        if (segment == 0) segment = source[^1].Segment;
        var same = source.Where(x => x.Segment == segment).ToArray();
        if (same.Length == 0) throw new ArgumentException("该时间段已移出缓冲区。", nameof(segment));
        long first = same[0].StartUs, last = same[^1].EndUs;
        long width = widthUs > 0 ? Math.Min(widthUs, last - first) : last - first;
        long start = Math.Clamp(positionUs ?? last, first, last - width);
        long end = start + width;
        var visible = new List<LyLinkRtosInterval>();
        Dictionary<uint, (string Name, long Time, int Intervals)> byId = [];
        long unknown = 0;
        foreach (var item in same)
        {
            if (item.DurationUs == 0 ? item.StartUs < start || item.StartUs > end : item.EndUs <= start || item.StartUs >= end)
                continue;
            visible.Add(item);
            long clipped = Math.Min(item.EndUs, end) - Math.Max(item.StartUs, start);
            if (item.IsGap) unknown += clipped;
            else
            {
                var previous = byId.GetValueOrDefault(item.TaskId);
                byId[item.TaskId] = (item.Name.Length > 0 ? item.Name : previous.Name ?? "",
                    previous.Time + clipped, previous.Intervals + 1);
            }
        }
        var tasks = byId.OrderBy(pair => pair.Key)
            .Select(pair => new LyLinkRtosUsage(pair.Key, pair.Value.Name, pair.Value.Time, pair.Value.Intervals)).ToArray();
        return new(segment, first, last, start, end, visible.ToArray(), tasks, unknown);
    }

    public (long Elapsed, long Unknown) Measure(long a, long b)
    {
        long left = Math.Clamp(Math.Min(a, b), StartUs, EndUs), right = Math.Clamp(Math.Max(a, b), StartUs, EndUs);
        long gaps = Rows.Where(r => r.IsGap).Sum(r => Math.Max(0, Math.Min(right, r.EndUs) - Math.Max(left, r.StartUs)));
        return (right - left, gaps);
    }
}

public sealed partial class LyLinkRtos
{
    public const int MaxCsvBytes = 4 * 1024 * 1024;
    const string Header = "segment,sequence,start_us,end_us,event,task_id,task_name,missing_events";

    public static string Csv(IEnumerable<LyLinkRtosInterval> rows)
    {
        var output = new StringBuilder();
        output.AppendLine(Header);
        int count = 0;
        foreach (var row in rows)
        {
            if (++count > Capacity || !ArchiveName(row.Name)) throw new InvalidDataException("调度区间数量或任务名无效。");
            // The fixed prefix keeps untrusted, printable task names literal in spreadsheet software.
            string name = row.IsGap ? "" : "\"Task:" + row.Name.Replace("\"", "\"\"") + "\"";
            string id = row.IsGap ? "" : row.TaskId.ToString(CultureInfo.InvariantCulture);
            string tag = row.IsGap ? row.Gap.ToString() : "Run";
            output.AppendLine(FormattableString.Invariant($"{row.Segment},{row.Sequence},{row.StartUs},{row.EndUs},{tag},{id},{name},{row.Missing}"));
        }
        if (count == 0) throw new InvalidDataException("暂无完整调度区间。");
        return output.ToString();
    }

    static bool PositiveOrZero(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    public static LyLinkRtos OpenCsv(string path) =>
        FromCsv(new UTF8Encoding(false, true).GetString(FirmwareFile.ReadLimited(path, MaxCsvBytes)));

    public static LyLinkRtos FromCsv(string csv)
    {
        if (csv.Length > MaxCsvBytes) throw new InvalidDataException("Trace CSV 超过 4 MiB。");
        using var reader = new StringReader(csv.TrimStart('\uFEFF'));
        var header = reader.ReadLine();
        if (header == SimpleHeader) return OpenSimple(reader);
        if (header != Header) throw new InvalidDataException("请选择完整记录或官网三列文件 start_us,end_us,task。");
        var capture = new LyLinkRtos { IsArchive = true };
        LyLinkRtosInterval? previous = null;
        while (reader.ReadLine() is { } line)
        {
            if (capture.Count >= Capacity) throw new InvalidDataException("Trace CSV 超过 20,000 行。");
            InvalidDataException Bad() => new($"Trace CSV 第 {capture.Count + 2} 行无效，检查字段、事件序号及时间连续性。");
            if (line.Length is 0 or > 256) throw Bad();
            string[] cells = line.Split(',');
            if (cells.Length != 8 || !PositiveOrZero(cells[0], out long segment) || segment is < 1 or > int.MaxValue ||
                !Number(cells[1], out uint sequence) || !PositiveOrZero(cells[2], out long start) ||
                !PositiveOrZero(cells[3], out long end) || end > 9007199254740991L || end < start || end - start > int.MaxValue ||
                !Number(cells[7], out uint missing) || missing > int.MaxValue) throw Bad();
            var gap = cells[4] switch
            {
                "Run" => LyLinkRtosGap.None,
                "Sequence" => LyLinkRtosGap.Sequence,
                "Transport" => LyLinkRtosGap.Transport,
                "Invalid" => LyLinkRtosGap.Invalid,
                "Unrecorded" => LyLinkRtosGap.Unrecorded,
                "Restart" => LyLinkRtosGap.Restart,
                _ => throw Bad()
            };
            string name = "";
            uint id = 0;
            if (gap == LyLinkRtosGap.None)
            {
                if (!Number(cells[5], out id) || missing != 0) throw Bad();
                string field = cells[6];
                if (!field.StartsWith("\"Task:", StringComparison.Ordinal) || !field.EndsWith('"') || field.Length < 7) throw Bad();
                name = field[6..^1].Replace("\"\"", "\"");
                if (!ArchiveName(name) || field[6..^1] != name.Replace("\"", "\"\"")) throw Bad();
            }
            else if (cells[5] != "" || cells[6] != "" || gap == LyLinkRtosGap.Sequence && missing == 0 ||
                     gap == LyLinkRtosGap.Restart && (start != end || missing != 0)) throw Bad();
            if (previous is { } prior)
            {
                if (prior.Gap == LyLinkRtosGap.Restart)
                {
                    if (segment != prior.Segment + 1 || start != 0) throw Bad();
                }
                else if (segment != prior.Segment || start != prior.EndUs ||
                         sequence != unchecked(prior.Sequence + prior.Missing + 1)) throw Bad();
            }
            var row = new LyLinkRtosInterval(segment, sequence, start, end, id, name, gap, missing);
            capture.Add(row);
            capture.segment = segment;
            previous = row;
        }
        if (capture.Count == 0) throw new InvalidDataException("Trace CSV 没有调度区间。");
        return capture;
    }
}
