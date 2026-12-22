namespace FluentUartAssist.Core;

// Coordinates are relative to the waveform, independent of the channel header.
public readonly record struct LogicFlag(int Id, double X, double Width, double Left)
{
    public static LogicFlag[] Arrange(TimeMarkers marks, long first, long last, double width, int dragging,
        Func<long, double>? project = null)
    {
        if (last <= first || width <= 0) return [];
        const double gap = 3;
        double remaining = width + gap;
        var flags = new List<(long Sample, LogicFlag Flag)>();
        // Only use priority to choose which labels fit. Crossing two cursors must also
        // exchange their visual order, even when both chips are wider than the gap.
        foreach (var m in marks.Items.Where(m => m.Sample >= first && m.Sample <= last)
            .OrderByDescending(m => m.Id == dragging)
            .ThenByDescending(m => m.Id == marks.Start || m.Id == marks.End)
            .ThenBy(m => m.Sample))
        {
            double w = Math.Max(24, 10 + m.Id.ToString().Length * 8);
            double x = project?.Invoke(m.Sample) ?? (m.Sample - first) * width / (last - first);
            if (w + gap <= remaining) remaining -= w + gap;
            else w = 0;
            flags.Add((m.Sample, new(m.Id, x, w, x)));
        }
        // Different samples may project onto the same physical pixel.
        var result = flags.OrderBy(f => f.Sample).ThenBy(f => f.Flag.Id).Select(f => f.Flag).ToArray();
        // Remove each chip's packed offset, then merge overlapping neighbours into
        // blocks with a common displacement. This keeps crowded labels centered.
        var blocks = new List<(int First, double Mean, int Count)>();
        double offset = 0;
        for (int i = 0; i < result.Length; i++)
        {
            var f = result[i];
            if (f.Width == 0) continue;
            result[i] = f with { Left = offset };
            double mean = f.X - f.Width / 2 - offset;
            int start = i, count = 1;
            while (blocks.Count > 0 && blocks[^1].Mean > mean)
            {
                var previous = blocks[^1];
                blocks.RemoveAt(blocks.Count - 1);
                start = previous.First;
                mean = (previous.Mean * previous.Count + mean * count) / (previous.Count + count);
                count += previous.Count;
            }
            blocks.Add((start, mean, count));
            offset += f.Width + gap;
        }
        for (int b = 0; b < blocks.Count; b++)
        {
            double shift = Math.Clamp(blocks[b].Mean, 0, remaining);
            int end = b + 1 < blocks.Count ? blocks[b + 1].First : result.Length;
            for (int i = blocks[b].First; i < end; i++)
                if (result[i].Width > 0) result[i] = result[i] with { Left = result[i].Left + shift };
        }
        return result;
    }
}
