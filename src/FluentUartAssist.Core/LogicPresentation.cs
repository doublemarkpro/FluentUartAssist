namespace FluentUartAssist.Core;

public sealed record ChannelStyle(int Pin, string Name = "", uint? Rgb = null, int Height = 57, bool Flip = false)
{
    public const int Minimum = 40, Maximum = 200;
}

public sealed record LogicPresentation(ChannelStyle[] Channels, double? Split, TimeMarkers Markers, double ListShare = .6, double DrawerWidth = 320)
{
    public void Validate(LogicCapture capture)
    {
        if (Channels is not { Length: <= 64 } || Markers == null || ListShare is not (>= .25 and <= .8) || DrawerWidth is not (>= 300 and <= 500) ||
            Split is double split && (!double.IsFinite(split) || split <= 0 || split >= 1))
            throw new InvalidDataException("工程的波形布局无效。");
        var pins = capture.Channels.Select(c => c.Id).ToHashSet();
        foreach (var c in Channels)
            if (c == null || !pins.Remove(c.Pin) || c.Height is < ChannelStyle.Minimum or > ChannelStyle.Maximum ||
                c.Rgb > 0xffffff || c.Name is not { Length: <= 64 } || c.Name.Any(char.IsControl))
                throw new InvalidDataException("工程的通道外观无效。");
        Markers.Validate(capture.Count);
    }
}

public readonly record struct TimeMark(int Id, long Sample);
public readonly record struct MarkerDistance(int Start, int End);

// IDs refer to insertion order, even after a marker is dragged past its neighbours.
public sealed record TimeMarkers(TimeMark[] Items, int Start, int End, int NextId, MarkerDistance[]? Distances = null)
{
    public const int Limit = 512;
    public static TimeMarkers Empty { get; } = new([], 0, 0, 1);
    public long Sample(int id) => Items.First(m => m.Id == id).Sample;

    // Use screen distance so a line stays equally easy to grab at every zoom level.
    public int HitLine(long left, long right, double width, double x)
    {
        if (right <= left || width <= 0 || x < 0 || x > width + 5) return 0;
        double best = 5;
        int id = 0;
        foreach (var mark in Items)
        {
            if (mark.Sample < left || mark.Sample > right) continue;
            double distance = Math.Abs(x - (mark.Sample - left) * width / (right - left));
            if (distance <= best) (best, id) = (distance, mark.Id);
        }
        return id;
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public long Delta => Items.Length == 0 ? 0 : Sample(End) - Sample(Start);

    // 2.0.4 stored one selected pair. An explicit empty list means the user removed all measurements.
    [System.Text.Json.Serialization.JsonIgnore]
    public MarkerDistance[] Groups => Distances ?? (Start == End ? [] : [new(Start, End)]);

    public long Difference(MarkerDistance pair) => Sample(pair.End) - Sample(pair.Start);

    // Picking the opposite endpoint swaps the pair, so even two markers can be reversed in one click.
    public MarkerDistance ReplaceEndpoint(MarkerDistance pair, bool end, int id)
    {
        if (id == (end ? pair.Start : pair.End)) return new(pair.End, pair.Start);
        return end ? pair with { End = id } : pair with { Start = id };
    }

    public void Validate(long count)
    {
        if (Items is not { Length: <= Limit } || NextId is < 1 or >= int.MaxValue ||
            Items.Any(m => m.Sample < 0 || m.Sample > count || m.Id <= 0 || m.Id >= NextId) ||
            Items.Select(m => m.Id).Distinct().Count() != Items.Length ||
            (Items.Length == 0 ? Start != 0 || End != 0 :
                !Items.Any(m => m.Id == Start) || !Items.Any(m => m.Id == End)))
            throw new InvalidDataException("时间标记或测量端点无效。");
        var ids = Items.Select(m => m.Id).ToHashSet();
        var groups = Groups;
        if (groups.Length > Limit || groups.Distinct().Count() != groups.Length ||
            groups.Any(p => p.Start == p.End || !ids.Contains(p.Start) || !ids.Contains(p.End)))
            throw new InvalidDataException("工程中的测量组无效。");
    }

    public TimeMarkers Add(long sample)
    {
        if (Items.Length >= Limit || NextId >= int.MaxValue - 1) throw new InvalidOperationException("标记已满，请先清理标记。");
        int previous = Items.Length == 0 ? NextId : Items[^1].Id;
        var groups = Groups;
        if (Items.Length > 0 && groups.Length < Limit) groups = [.. groups, new(previous, NextId)];
        return new([.. Items, new(NextId, sample)], previous, NextId, NextId + 1, groups);
    }

    public TimeMarkers SetDistance(MarkerDistance pair, int index = -1)
    {
        var groups = Groups;
        if (index < -1 || index >= groups.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (pair.Start == pair.End || !Items.Any(m => m.Id == pair.Start) || !Items.Any(m => m.Id == pair.End))
            throw new ArgumentException("请选择两个不同的标记。");
        int other = Array.IndexOf(groups, pair);
        if (other >= 0 && other != index)
            throw new ArgumentException("这组时间距离已存在。");
        if (index < 0 && groups.Length >= Limit) throw new ArgumentException("测量组已满，请先移除部分测量。");
        MarkerDistance[] result = index < 0 ? [.. groups, pair] : [.. groups];
        if (index >= 0) result[index] = pair;
        return this with { Start = pair.Start, End = pair.End, Distances = result };
    }

    public TimeMarkers RemoveDistance(MarkerDistance pair) =>
        this with { Distances = Groups.Where(p => p != pair).ToArray() };

    public TimeMarkers Move(int id, long sample) =>
        this with { Items = Items.Select(m => m.Id == id ? m with { Sample = sample } : m).ToArray() };

    public TimeMarkers Remove(int id)
    {
        var rest = Items.Where(m => m.Id != id).ToArray();
        if (rest.Length == 0) return Empty;
        int start = Start == id ? rest.FirstOrDefault(m => m.Id != End, rest[0]).Id : Start;
        int end = End == id ? rest.LastOrDefault(m => m.Id != start, rest[^1]).Id : End;
        return new(rest, start, end, NextId, Groups.Where(p => p.Start != id && p.End != id).ToArray());
    }
}
