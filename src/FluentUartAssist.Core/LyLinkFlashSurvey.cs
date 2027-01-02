namespace FluentUartAssist.Core;

/// <summary>Never represents unread bytes as erased data. A sampled result cannot be saved as a backup.</summary>
public sealed record LyLinkFlashCell(int Address, int Length, int Read, int NonFF, int Differences, int? First, string Sections)
{
    public string State => Read == 0 ? "未读" : Differences > 0 ? "有差异" :
        Read < Length ? NonFF > 0 ? "已发现数据" : "未发现，仍需完整读取" : NonFF == 0 ? "全 FF" : "有数据";
}

public static class LyLinkFlashSurvey
{
    public static LyLinkMcuFlashRange[] Samples(LyLinkMcuFlashRange range, int step)
    {
        Check(step);
        List<LyLinkMcuFlashRange> samples = [];
        for (int a = range.Address; a < range.End; a += step)
        {
            int n = Math.Min(step, range.End - a);
            if (n <= 96) samples.Add(new(range.Chip, a, n));
            else foreach (int offset in new[] { 0, (n - 32) / 2, n - 32 })
                samples.Add(new(range.Chip, a + offset, 32));
        }
        return samples.ToArray();
    }

    static void Check(int step)
    {
        if (step is not (2048 or 4096 or 8192 or 16384 or 32768)) throw new ArgumentOutOfRangeException(nameof(step));
    }

    public static LyLinkFlashCell[] Measure(LyLinkFlashChip chip, int step, IEnumerable<FlashBlock> reads,
        LyLinkMcuFlashComparison? comparison = null)
    {
        Check(step);
        var blocks = reads.OrderBy(r => r.Address).ToArray();
        var all = LyLinkMcuFlashRange.Entire(chip);
        int pos = all.Address;
        foreach (var block in blocks)
        {
            if (block.Address < pos || block.Data.Length < 1 || block.Data.Length > all.End - block.Address)
                throw new InvalidDataException("采集范围重叠或越界。");
            pos = block.End;
        }
        List<LyLinkFlashCell> cells = [];
        int i = 0;
        for (int a = all.Address; a < all.End; a += step)
        {
            int read = 0, used = 0, diff = 0;
            int? first = null;
            while (i < blocks.Length && blocks[i].Address < a + step)
            {
                var b = blocks[i];
                for (int p = Math.Max(a, b.Address); p < Math.Min(b.End, a + step); p++)
                {
                    byte v = b.Data[p - b.Address];
                    read++;
                    if (v != 255) used++;
                    if (comparison?.Expected(p) is byte wanted && v != wanted)
                    {
                        first ??= p;
                        diff++;
                    }
                }
                if (b.End > a + step) break;
                i++;
            }
            cells.Add(new(a, step, read, used, diff, first, comparison?.SegmentsAt(a, a + step) ?? ""));
        }
        return [.. cells];
    }
}
