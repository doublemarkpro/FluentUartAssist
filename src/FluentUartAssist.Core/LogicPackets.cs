namespace FluentUartAssist.Core;

// Work on sampled symbols, not the UART list's display strings. A newline
// or gap can split a display row in the middle of a binary packet.
public static class LogicPackets
{
    // A series can have a previously decoded window smaller than the new
    // selection. Preserve that context and also read traffic around new matches.
    public static LogicReport Context(LogicCapture capture, LogicSeries? series, LogicReport original,
        FrameSpec spec, LogicViewport decoded, LogicViewport view, LogicViewport scope, CancellationToken token)
    {
        bool empty = original.Pending || original.Frames.Length == 0;
        bool onlyPackets = original.Plan.Protocol != null && !original.Plan.Mixed;
        if (!empty && !onlyPackets && (series == null || decoded.Left <= scope.Left && decoded.Right >= scope.Right))
            return original;

        var plan = onlyPackets ? original.Plan with { Mixed = true } : original.Plan;
        LogicReport Read(LogicViewport area)
        {
            var input = series?.DecoderInput(area, plan, token) ?? capture;
            return new(input, plan, LogicDecoder.Decode(input, plan, token, spec), original.Field);
        }
        if (series == null) return Read(scope);
        var prior = empty ? view : decoded;
        if (prior.Left <= scope.Right && scope.Left <= prior.Right)
            return Read(new(Math.Min(prior.Left, scope.Left), Math.Max(prior.Right, scope.Right)));
        if (empty) return Read(scope);
        // Do not scan a potentially hours-long gap between disjoint windows.
        var before = onlyPackets ? Read(prior) : original;
        var current = Read(scope);
        return new(capture, plan, prior.Left < scope.Left ? [.. before.Frames, .. current.Frames] :
            [.. current.Frames, .. before.Frames], original.Field);
    }

    // Insert the selected packets into the bus timeline. Compare start samples,
    // not time spans: a rounded UART stop bit can overlap the next start bit.
    public static LogicReport Highlight(LogicCapture capture, LogicReport context, LogicReport packets,
        CancellationToken token = default)
    {
        var plan = context.Plan with { Protocol = packets.Plan.Protocol, Mixed = true };
        var rows = new List<LogicFrame>();
        var matches = packets.Frames.GroupBy(f => f.Channel).ToDictionary(g => g.Key, g => g.ToArray());
        var positions = new Dictionary<int, int>();
        int bytes = 2_000_000, fields = 500_000;
        void Add(LogicFrame row)
        {
            if (rows.Count >= 100_000 || (bytes -= row.Symbols.Length) < 0 || (fields -= row.Protocol?.Values.Length ?? 0) < 0)
                throw new InvalidDataException("合并后的数据过多，请缩小解码范围。");
            // Recalculate request/response pairs without touching the original report.
            rows.Add(plan.Tx >= 0 ? row with { TimedOut = false, ResponseMs = null } : row);
        }
        foreach (var packet in packets.Frames) Add(packet);
        foreach (var row in context.Frames)
        {
            token.ThrowIfCancellationRequested();
            if (row.Bus != "UART" || !matches.TryGetValue(row.Channel, out var group))
            {
                Add(row);
                continue;
            }
            int i = positions.GetValueOrDefault(row.Channel);
            int from = 0;
            void Remainder(int end)
            {
                if (end == from) return;
                if (from == 0 && end == row.Symbols.Length) { Add(row); return; }
                var part = row.Symbols[from..end];
                var error = part.FirstOrDefault(s => s.Error != null).Error;
                var raw = new LogicFrame("UART", row.Channel, part, "", error) { Format = row.Format };
                Add(raw.DecodeText(row.Uart?.Mode ?? LogicEncoding.Auto, context.Plan.Mixed));
            }
            while (i < group.Length && group[i].Start <= row.Symbols[^1].Start)
            {
                var packet = group[i];
                int end = from;
                while (end < row.Symbols.Length && row.Symbols[end].Start < packet.Start) end++;
                Remainder(end);
                from = end;
                long last = packet.Symbols[^1].Start;
                while (from < row.Symbols.Length && row.Symbols[from].Start <= last) from++;
                if (last > row.Symbols[^1].Start) break;
                i++;
            }
            positions[row.Channel] = i;
            Remainder(row.Symbols.Length);
        }
        return new(capture, plan, LogicDecoder.Timeline(capture, plan, rows), context.Field);
    }

    public static LogicReport Extract(LogicCapture capture, LogicSeries? series, LogicPlan plan, FrameSpec spec,
        LogicViewport selection, int? channel = null, CancellationToken token = default)
    {
        if (selection.Left < 0 || selection.Right > capture.Count || selection.Width <= 0)
            throw new ArgumentException("提取范围超出采集时间。");
        var buses = plan.Buses.Where(b => b.Kind == LogicKind.Uart && (channel == null || b.A == channel))
            .Select(b => b with { UseProtocol = true }).ToArray();
        if (buses.Length == 0) throw new ArgumentException("请先添加 UART 解码器并确认波特率。");
        var parser = new WireParser(spec);
        var frames = new List<LogicFrame>();
        int byteBudget = 2_000_000, valueBudget = 500_000;
        foreach (var bus in buses)
        {
            token.ThrowIfCancellationRequested();
            // The selection constrains the first byte. Read ahead to finish a
            // packet even if only its header was marked. Keep global sample times.
            double samples = capture.Rate * (1d + bus.Bits + (bus.Parity != 0 ? 1 : 0) + bus.Stops) / Math.Max(1, bus.Baud);
            int maximum = spec.FixedLength > 0 ? spec.FixedLength : FrameSpec.MaxSize;
            long tail = (long)Math.Ceiling(samples * maximum * (spec.Escaped ? 4 : 2));
            // Starting the UART decoder inside the preceding byte can make a
            // data transition look like a start bit. Synchronize on earlier
            // traffic first, then discard bytes strictly before the selection.
            long lead = (long)Math.Ceiling(samples * FrameSpec.MaxSize);
            var range = new LogicViewport(Math.Max(0, selection.Left - lead),
                Math.Min(capture.Count, selection.Right + tail));
            var input = series?.DecoderInput(range, new([bus]), token) ?? Slice(capture, bus.A, range);
            var symbols = LogicDecoder.Serial(input, bus, token);
            int first = symbols.FindIndex(s => s.End > selection.Left);
            if (first < 0 || symbols[first].Start >= selection.Right) continue;
            symbols.RemoveRange(0, first);
            if ((byteBudget -= symbols.Count) < 0) throw new InvalidDataException("超过 200 万字节，请缩小选区。");
            parser.FeedCapture(symbols.Select(s => s.Value).ToArray(), DateTime.UnixEpoch, (wire, offset, count) =>
            {
                if (symbols[offset].Start >= selection.Right) return;
                if (frames.Count >= 100_000 || (valueBudget -= wire.Values.Length) < 0)
                    throw new InvalidDataException("报文或字段过多，请缩小选区。");
                var part = symbols.GetRange(offset, count).ToArray();
                var error = part.FirstOrDefault(s => s.Error != null).Error ?? (wire.Valid ? null : wire.Status);
                frames.Add(new("UART", bus.A, part, wire.Layout?.Name ?? spec.Name, error, wire)
                    { Format = LogicRadix.Hex, Category = "协议" });
            }, token);
        }
        return new(capture, new(buses, spec), frames.OrderBy(f => f.Start).ThenBy(f => f.Channel).ToArray());
    }

    private static LogicCapture Slice(LogicCapture capture, int pin, LogicViewport range)
    {
        var signal = capture.Channel(pin);
        int first = signal.After(range.Left - 1), end = signal.After(range.Right - 1);
        var slice = signal with { Initial = signal.High(range.Left - 1), Edges = signal.Edges[first..end] };
        return new(capture.Rate, range.Right, [slice], []);
    }
}
