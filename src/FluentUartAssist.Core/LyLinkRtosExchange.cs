using System.Text;

namespace FluentUartAssist.Core;

public sealed partial class LyLinkRtos
{
    public const string SimpleHeader = "start_us,end_us,task";
    public bool FromSimpleTable { get; private set; }
    readonly Queue<LyLinkRtosSnapshot> batches = [];
    public IReadOnlyList<LyLinkRtosSnapshot> RecentBatches => batches.ToArray();

    static bool ArchiveName(string s) => s.Length <= 64 && s.All(c => c != ',' && !char.IsControl(c));

    static LyLinkRtos OpenSimple(StringReader input)
    {
        var result = new LyLinkRtos { IsArchive = true, FromSimpleTable = true };
        Dictionary<string, uint> lanes = new(StringComparer.Ordinal);
        long last = -1;
        uint seq = 0;
        int number = 1;
        while (input.ReadLine() is { } line)
        {
            number++;
            InvalidDataException Bad() => new($"第 {number} 行无法读取。请核对任务名及起止微秒数，区间不能重叠。");
            if (line.Length > 160) throw Bad();
            var fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length != 3 || !PositiveOrZero(fields[0], out var begin) ||
                !PositiveOrZero(fields[1], out var end) || begin < last || end <= begin ||
                end > 9007199254740991L || end - begin > int.MaxValue || last >= 0 && begin - last > int.MaxValue) throw Bad();
            var name = fields[2];
            if (name.Contains('"'))
            {
                if (name.Length < 2 || name[0] != '"' || name[^1] != '"') throw Bad();
                name = name[1..^1].Replace("\"\"", "\"");
                if (fields[2] != "\"" + name.Replace("\"", "\"\"") + "\"") throw Bad();
            }
            if (string.IsNullOrWhiteSpace(name) || !ArchiveName(name)) throw Bad();
            if (!lanes.TryGetValue(name, out uint lane))
            {
                if (lanes.Count == MaxTasks) throw new InvalidDataException("任务名超过 256 种。");
                lanes[name] = lane = (uint)lanes.Count + 1;
            }
            bool gap = last >= 0 && begin > last;
            if (result.Count + (gap ? 2 : 1) > Capacity) throw new InvalidDataException("含空档的区间超过 20,000 条。");
            if (gap) result.Add(new(1, seq++, last, begin, 0, "", LyLinkRtosGap.Unrecorded, 0));
            result.Add(new(1, seq++, begin, end, lane, name, LyLinkRtosGap.None, 0));
            last = end;
        }
        if (result.Count == 0) throw new InvalidDataException("文件中没有调度区间。");
        return result;
    }

    public static string SimpleCsv(IEnumerable<LyLinkRtosInterval> rows)
    {
        var result = new StringBuilder().AppendLine(SimpleHeader);
        long? segment = null;
        int count = 0;
        foreach (var row in rows)
        {
            segment ??= row.Segment;
            if (segment != row.Segment || row.Gap == LyLinkRtosGap.Restart)
                throw new InvalidDataException("多段记录无法共用一个时间轴，请使用完整格式。");
            if (row.IsGap || row.DurationUs <= 0) continue;
            string name = string.IsNullOrWhiteSpace(row.Name) ? $"#{row.TaskId}" : row.Name;
            if (!ArchiveName(name) || "=+-@".Contains(name.TrimStart()[0]) || name.Contains('"') || name.Trim() != name)
                throw new InvalidDataException("任务名含三列格式无法安全保留的字符，请使用完整格式。");
            result.AppendLine(FormattableString.Invariant($"{row.StartUs},{row.EndUs},{name}"));
            count++;
        }
        if (count == 0) throw new InvalidDataException("没有可以保存的运行区间。");
        return result.ToString();
    }
}
