namespace FluentUartAssist.Core;

public sealed record LogicQuality(string Source, int Frames, int BadFrames, int Symbols, int BadSymbols,
    int Timeouts, int Nacks, KeyValuePair<string, int>[] Issues)
{
    public double? PassRate => Frames == 0 ? null : (Frames - BadFrames) * 100d / Frames;

    // Status is the primary frame outcome. Symbol errors and I²C NACKs are independent observations.
    public static LogicQuality[] Summarize(IEnumerable<LogicFrame> frames)
    {
        return frames.GroupBy(f => (f.Channel, f.Bus)).OrderBy(g => g.Key.Channel).ThenBy(g => g.Key.Bus)
            .Select(group =>
            {
                int bytes = 0, bad = 0, timeouts = 0, nacks = 0, issues = 0;
                var reasons = new Dictionary<string, int>();
                foreach (var f in group)
                {
                    if (f.TimedOut) timeouts++;
                    if (f.Status != "正常")
                    {
                        issues++;
                        reasons[f.Status] = reasons.GetValueOrDefault(f.Status) + 1;
                    }
                    bytes += f.Symbols.Length;
                    foreach (var symbol in f.Symbols)
                    {
                        if (symbol.Error != null) bad++;
                        if (symbol.Nack) nacks++;
                    }
                }
                return new LogicQuality(group.First().Source, group.Count(), issues, bytes, bad, timeouts, nacks,
                    reasons.OrderByDescending(r => r.Value).ToArray());
            }).ToArray();
    }
}
