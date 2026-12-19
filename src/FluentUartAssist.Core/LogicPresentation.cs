namespace FluentUartAssist.Core;

public sealed record ChannelStyle(int Pin, string Name = "", uint? Rgb = null, int Height = 57)
{
    public const int Minimum = 40, Maximum = 200;
}

public sealed record LogicPresentation(ChannelStyle[] Channels, double? Split, TimeMarkers Markers)
{
    public void Validate(LogicCapture capture)
    {
        if (Channels is not { Length: <= 64 } || Markers == null ||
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

// IDs refer to insertion order, even after a marker is dragged past its neighbours.
public sealed record TimeMarkers(TimeMark[] Items, int Start, int End, int NextId)
{
    public const int Limit = 512;
    public static TimeMarkers Empty { get; } = new([], 0, 0, 1);
    public long Sample(int id) => Items.First(m => m.Id == id).Sample;
    [System.Text.Json.Serialization.JsonIgnore]
    public long Delta => Items.Length == 0 ? 0 : Sample(End) - Sample(Start);

    public void Validate(long count)
    {
        if (Items is not { Length: <= Limit } || NextId is < 1 or >= int.MaxValue ||
            Items.Any(m => m.Sample < 0 || m.Sample > count || m.Id <= 0 || m.Id >= NextId) ||
            Items.Select(m => m.Id).Distinct().Count() != Items.Length ||
            (Items.Length == 0 ? Start != 0 || End != 0 :
                !Items.Any(m => m.Id == Start) || !Items.Any(m => m.Id == End)))
            throw new InvalidDataException("时间标记或测量端点无效。");
    }

    public TimeMarkers Add(long sample)
    {
        if (Items.Length >= Limit || NextId >= int.MaxValue - 1) throw new InvalidOperationException("标记已满，请先清理标记。");
        return new([.. Items, new(NextId, sample)], Items.Length == 0 ? NextId : Items[^1].Id, NextId, NextId + 1);
    }

    public TimeMarkers Move(int id, long sample) =>
        this with { Items = Items.Select(m => m.Id == id ? m with { Sample = sample } : m).ToArray() };

    public TimeMarkers Remove(int id)
    {
        var rest = Items.Where(m => m.Id != id).ToArray();
        if (rest.Length == 0) return Empty;
        int start = Start == id ? rest.FirstOrDefault(m => m.Id != End, rest[0]).Id : Start;
        int end = End == id ? rest.LastOrDefault(m => m.Id != start, rest[^1]).Id : End;
        return new(rest, start, end, NextId);
    }
}
