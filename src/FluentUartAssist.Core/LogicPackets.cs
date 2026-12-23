namespace FluentUartAssist.Core;

// Work on sampled symbols, not the UART list's display strings. A newline
// or gap can split a display row in the middle of a binary packet.
public static class LogicPackets
{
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
