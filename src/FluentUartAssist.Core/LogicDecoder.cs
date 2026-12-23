using System.Numerics;
using System.Text;

namespace FluentUartAssist.Core;

public enum LogicKind { Uart, Spi, I2c, Modbus }

public static class LogicSerialRate
{
    public const int Minimum = 2, Recommended = 4;
    public static bool CanDecode(long rate, int baud) => baud > 0 && rate >= (long)baud * Minimum;
    public static bool IsTrial(long rate, int baud) => CanDecode(rate, baud) && rate < (long)baud * Recommended;

    public static string? Guidance(long rate, int baud, int pin)
    {
        if (pin < 0) return "请先选择串口通道。";
        if (baud <= 0) return $"CH{pin} · 请输入正整数波特率。";
        long target = (long)baud * Recommended;
        if (rate >= target) return null;
        static string Hz(long hz) => hz % 1_000_000 == 0 ? $"{hz / 1_000_000} MHz" :
            hz % 1000 == 0 ? $"{hz / 1000} kHz" : $"{hz} Hz";
        long next = LogicSampling.Rates.FirstOrDefault(hz => hz >= target);
        string action = CanDecode(rate, baud) ? "低采样试解，数据可能有误。" : $"不足 {Minimum} 点/位，无法解码。";
        return $"CH{pin} · 录波 {Hz(rate)} · {baud} 波特 · {(double)rate / baud:F2} 点/位\n" +
            $"{action}建议用 {Hz(next == 0 ? target : next)} 或更高采样率重新采集。";
    }
}

public sealed record LogicBus(LogicKind Kind, int A, int B = -1, int C = -1, int Select = -1,
    int Baud = 115200, int Mode = 0, bool Invert = false, bool Reverse = false,
    int Bits = 8, int Parity = 0, int Stops = 1, bool RejectGlitches = true,
    LogicRadix Format = LogicRadix.Auto, bool UseProtocol = true, LogicEncoding TextEncoding = LogicEncoding.Auto)
{
    public int[] Pins => new[] { A, B, C, Select }.Where(x => x >= 0).ToArray();
    public bool IsTrial(long rate) => Kind is LogicKind.Uart or LogicKind.Modbus && LogicSerialRate.IsTrial(rate, Baud);

    public static LogicBus Draft(LogicKind kind, LogicCapture capture, IReadOnlyList<LogicBus> existing,
        Func<LogicChannel, string>? channelName = null)
    {
        if (capture.Channels.Length == 0) throw new ArgumentException("采集文件没有通道。");
        var used = existing.SelectMany(b => b.Pins).ToHashSet();
        var lines = capture.Channels.OrderBy(ch => used.Contains(ch.Id)).ToArray();
        if (kind is LogicKind.Uart or LogicKind.Modbus)
        {
            var template = existing.LastOrDefault(d => d.Kind == kind);
            int baud = template != null && LogicSerialRate.CanDecode(capture.Rate, template.Baud)
                ? template.Baud : (int)Math.Clamp(capture.Rate / LogicSerialRate.Recommended, 1, 115200);
            var signal = existing.Count == 0 ? lines.MaxBy(ch => ch.Edges.Length)! : lines[0];
            return template == null ? new(kind, signal.Id, Baud: baud) : template with { A = signal.Id, Baud = baud };
        }
        if (lines.Length < 2) throw new ArgumentException("SPI 和 I²C 至少需要两路信号，请检查采集通道。");

        // Prefer explicit signal names over guesses. Leave optional, unlabeled lines disconnected.
        int Named(params string[] labels) => lines.FirstOrDefault(ch =>
            (channelName?.Invoke(ch) ?? ch.Name).Split([' ', '_', '-', '.', '/', '#'], StringSplitOptions.RemoveEmptyEntries)
                .Any(word => labels.Contains(word, StringComparer.OrdinalIgnoreCase)))?.Id ?? -1;
        int Free(params int[] reserved) => lines.FirstOrDefault(ch => !reserved.Contains(ch.Id))?.Id ?? -1;

        if (kind == LogicKind.I2c)
        {
            int scl = Named("SCL"), sda = Named("SDA");
            if (scl < 0) scl = Free(sda);
            if (sda < 0 || sda == scl) sda = Free(scl);
            return new(kind, scl, sda, Format: LogicRadix.Hex);
        }
        int clk = Named("CLK", "SCK", "SCLK"), mosi = Named("MOSI", "COPI"),
            miso = Named("MISO", "CIPO"), select = Named("CS", "NCS", "SS", "CSN");
        if (clk < 0) clk = Free(mosi, miso, select);
        if (mosi < 0 && miso < 0) mosi = Free(clk, select);
        return new(kind, clk, mosi, miso, select, Format: LogicRadix.Hex);
    }
    public string Label => Kind switch
    {
        LogicKind.Spi => $"SPI · 模式 {Mode} · CLK CH{A}" + (B >= 0 ? $" / MOSI CH{B}" : "") +
            (C >= 0 ? $" / MISO CH{C}" : "") + (Select >= 0 ? $" / CS CH{Select}" : ""),
        LogicKind.I2c => $"I²C · SCL CH{A} / SDA CH{B}",
        _ => $"{(Kind == LogicKind.Modbus ? "Modbus RTU" : "UART")} · CH{A} · {Baud} · {Bits}{"NEO"[Math.Clamp(Parity, 0, 2)]}{Stops}" +
            (Invert ? " · 反相" : "") + (Reverse ? " · MSB" : "")
    };
}

public readonly record struct LogicSymbol(long Start, long End, byte Value, string? Error = null, bool Nack = false);

public sealed record LogicFrame(string Bus, int Channel, LogicSymbol[] Symbols, string Meaning,
    string? Error = null, WireFrame? Protocol = null)
{
    public long Start => Symbols[0].Start;
    public long End => Symbols[^1].End;
    public LogicRadix Format { get; init; }
    public string Category { get; init; } = "";
    public UartText? Uart
    {
        get => field ?? (Bus == "UART" && Protocol == null && Category != "协议"
            ? UartText.Decode(Symbols, LogicEncoding.Auto) : null);
        init;
    }
    public byte[] Bytes => Symbols.Select(c => c.Value).ToArray();
    public double? ResponseMs { get; internal set; }
    public bool TimedOut { get; internal set; }
    public string Status => TimedOut ? "应答超时" : Error ?? "正常";
    public string Source => $"CH{Channel} {Bus}";
    public string Text => Uart?.Text ?? LogicText.SingleLine(Encoding.UTF8.GetString(Bytes).Replace('\0', '·'));

    internal LogicFrame DecodeText(LogicEncoding mode, bool mixed)
    {
        var uart = UartText.Decode(Symbols, mode);
        return this with { Uart = uart, Category = mixed ? uart.Category : "" };
    }
}

public sealed record LogicPlan(LogicBus[] Buses, FrameSpec? Protocol = null,
    int Tx = -1, int Rx = -1, int TimeoutMs = 1000, double GapChars = 3.5, bool SplitLines = true,
    bool Mixed = false);

public static class LogicDecoder
{
    public static LogicFrame[] Decode(LogicCapture capture, LogicPlan plan, CancellationToken token = default,
        FrameSpec? uartFraming = null)
    {
        if (plan.Buses.Length == 0) throw new ArgumentException("请选择解码通道。");
        if (plan.GapChars is not (>= 0.1 and <= 10000) || plan.TimeoutMs <= 0)
            throw new ArgumentException("请检查分帧间隔和应答超时。");
        var frames = new List<LogicFrame>();
        var parser = plan.Protocol == null ? null : new WireParser(plan.Protocol);
        // Ordinary bus decoding needs only the packet boundaries, not a field
        // evaluation or an implicit change to the user's protocol selection.
        var boundaries = uartFraming == null || plan.Protocol != null ? null :
            new WireParser(uartFraming with { Fields = [], Layouts = [] });
        int budget = 2_000_000, symbolBudget = 2_000_000, valueBudget = 500_000;
        void Append(LogicFrame frame)
        {
            // Rejected overlapping protocol candidates may reuse the same input bytes.
            if ((symbolBudget -= frame.Symbols.Length) < 0) throw Limit();
            if (frames.Count >= 100_000 || (valueBudget -= frame.Protocol?.Values.Length ?? 0) < 0)
                throw new InvalidDataException("报文或字段过多，请减少解码通道或缩短采集。");
            frames.Add(frame);
        }
        foreach (var bus in plan.Buses)
        {
            token.ThrowIfCancellationRequested();
            if (bus.Pins.Distinct().Count() != bus.Pins.Length)
                throw new ArgumentException("同一总线的信号线不能重复。");
            foreach (var pin in bus.Pins) capture.Channel(pin);
            bool mixed = plan.Mixed && bus.Kind == LogicKind.Uart;
            bool useProtocol = parser != null && bus.UseProtocol && bus.Kind != LogicKind.Modbus &&
                (!plan.Mixed || mixed);
            void Raw(string name, int pin, List<LogicSymbol> data, string meaning, string? issue)
            {
                var part = data.ToArray();
                var frame = new LogicFrame(name, pin, part, meaning, issue ?? FirstError(part)) { Format = bus.Format };
                Append(name == "UART" ? frame.DecodeText(bus.TextEncoding, mixed) : frame);
            }
            void Stream(string name, int pin, List<LogicSymbol> data, string meaning, string? issue)
            {
                if (data.Count == 0) return;
                if ((budget -= data.Count) < 0) throw Limit();
                if (useProtocol && parser != null && plan.Protocol != null)
                {
                    // Each wire or transaction is isolated. Reuse validated layouts for short SPI transfers.
                    parser.ResetPending();
                    int cursor = 0;
                    WireFrame? rejected = null;
                    int rejectedEnd = 0;
                    void Protocol(WireFrame frame, int offset, int length)
                    {
                        var part = data.GetRange(offset, length).ToArray();
                        Append(new(name, pin, part, frame.Layout?.Name ?? plan.Protocol.Name,
                            issue ?? FirstError(part) ?? (frame.Valid ? null : frame.Status), frame)
                            { Format = bus.Format, Category = "协议" });
                    }
                    void FlushUntil(int offset)
                    {
                        // The wire parser can report overlapping failed candidates. Clip
                        // their ranges so every original UART symbol is emitted once.
                        if (rejected != null)
                        {
                            int end = Math.Min(offset, rejectedEnd);
                            Protocol(rejected, cursor, end - cursor);
                            cursor = end;
                            rejected = null;
                        }
                        if (cursor < offset)
                            GroupSerial(capture, bus, plan, data.GetRange(cursor, offset - cursor), Raw, token);
                        cursor = offset;
                    }
                    parser.FeedLocated(data.Select(b => b.Value).ToArray(), DateTime.UnixEpoch, (frame, offset, length) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!mixed) { Protocol(frame, offset, length); return; }
                        FlushUntil(offset);
                        if (frame.Valid)
                        {
                            Protocol(frame, offset, length);
                            cursor = offset + length;
                        }
                        else
                        {
                            rejected = frame;
                            rejectedEnd = offset + length;
                        }
                    }, endOfCapture: mixed);
                    if (mixed) FlushUntil(data.Count);
                    return;
                }
                Raw(name, pin, data, meaning, issue);
            }
            switch (bus.Kind)
            {
                case LogicKind.Uart:
                case LogicKind.Modbus:
                    var uart = Serial(capture, bus, token);
                    if (bus.Kind == LogicKind.Uart && useProtocol)
                        Stream("UART", bus.A, uart, "", null);
                    else if (bus.Kind == LogicKind.Uart && boundaries != null)
                    {
                        int cursor = 0;
                        void RawUntil(int end)
                        {
                            if (end > cursor)
                                GroupSerial(capture, bus, plan, uart.GetRange(cursor, end - cursor), Stream, token);
                        }
                        boundaries.FeedCapture(uart.Select(s => s.Value).ToArray(), DateTime.UnixEpoch, (wire, offset, length) =>
                        {
                            if (!wire.Valid) return;
                            RawUntil(offset);
                            Stream("UART", bus.A, uart.GetRange(offset, length), "", null);
                            cursor = offset + length;
                        }, token);
                        RawUntil(uart.Count);
                    }
                    else
                        GroupSerial(capture, bus, plan, uart, Stream, token);
                    break;
                case LogicKind.Spi: Spi(capture, bus, Stream, token); break;
                case LogicKind.I2c: I2c(capture, bus, Stream, token); break;
            }
        }
        return Timeline(capture, plan, frames);
    }

    internal static LogicFrame[] Timeline(LogicCapture capture, LogicPlan plan, List<LogicFrame> frames)
    {
        frames.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Channel.CompareTo(b.Channel));
        if (plan.Tx >= 0 && plan.Rx >= 0 && plan.Tx != plan.Rx)
        {
            LogicFrame? request = null;
            foreach (var f in frames)
            {
                if (f.Bus is not ("UART" or "RTU")) continue;
                if (f.Channel == plan.Tx)
                {
                    if (request != null && capture.Ms(f.Start - request.End) >= plan.TimeoutMs) request.TimedOut = true;
                    request = f;
                }
                else if (request != null && f.Channel == plan.Rx && f.Start >= request.End)
                {
                    f.ResponseMs = capture.Ms(f.Start - request.End);
                    request.TimedOut = f.ResponseMs > plan.TimeoutMs;
                    request = null;
                }
            }
            if (request != null && capture.Ms(capture.Count - request.End) >= plan.TimeoutMs) request.TimedOut = true;
        }
        return frames.ToArray();
    }

    private delegate void Sink(string name, int pin, List<LogicSymbol> data, string meaning, string? error);
    private static string? FirstError(IEnumerable<LogicSymbol> data) => data.FirstOrDefault(b => b.Error != null).Error;
    private static InvalidDataException Limit() => new("超过 200 万字节，请减少解码通道或缩短采集。");

    internal static List<LogicSymbol> Serial(LogicCapture capture, LogicBus bus, CancellationToken token, int limit = int.MaxValue)
    {
        if (!LogicSerialRate.CanDecode(capture.Rate, bus.Baud))
            throw new ArgumentException(LogicSerialRate.Guidance(capture.Rate, bus.Baud, bus.A));
        if (bus.Bits is not (7 or 8) || bus.Parity is < 0 or > 2 || bus.Stops is not (1 or 2))
            throw new ArgumentException($"CH{bus.A} 串口设置无效，支持 7/8 数据位、N/E/O 和 1/2 停止位。");
        var channel = capture.Channel(bus.A);
        var data = new List<LogicSymbol>();
        double bit = (double)capture.Rate / bus.Baud;
        bool trial = bus.IsTrial(capture.Rate);
        int stop = bus.Bits + 1 + (bus.Parity != 0 ? 1 : 0);
        long next = 0;
        for (int i = 0; i < channel.Edges.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long t = channel.Edges[i];
            if (t < next || (channel.Initial ^ bus.Invert ^ ((i & 1) != 0)) == false) continue;
            // Reject short idle spikes before a false start, without changing the captured waveform.
            if (bus.RejectGlitches && i > 0 && t - channel.Edges[i - 1] < bit * .35) continue;
            // The first sample after a falling edge is up to one sample late.
            // At low density, center that uncertainty at t - 0.5 before rounding.
            // Use integer arithmetic to keep exact half-sample ties consistent.
            long At(double offset) => t + (trial
                ? (long)(2 * offset) * capture.Rate / (2L * bus.Baud)
                : (long)Math.Round(offset * bit));
            bool Read(int offset) => channel.High(At(offset + .5)) ^ bus.Invert;
            if (At(stop + bus.Stops - .5) >= capture.Count) break;
            if (Read(0)) continue;
            int value = 0;
            for (int k = 0; k < bus.Bits; k++)
                if (Read(k + 1)) value |= 1 << (bus.Reverse ? bus.Bits - k - 1 : k);
            string? error = null;
            if (bus.Parity != 0 && ((BitOperations.PopCount((uint)value) + (Read(stop - 1) ? 1 : 0)) & 1) != bus.Parity - 1)
                error = "奇偶校验错误";
            for (int k = 0; k < bus.Stops; k++)
                if (!Read(stop + k)) error = "停止位错误";
            next = At(stop + bus.Stops - .5);
            data.Add(new(t, Math.Min(capture.Count, At(stop + bus.Stops)), (byte)value, error));
            if (data.Count == limit) break;
            if (data.Count > 2_000_000) throw Limit();
        }
        return data;
    }

    private static void GroupSerial(LogicCapture capture, LogicBus bus, LogicPlan plan, List<LogicSymbol> data, Sink emit, CancellationToken token)
    {
        bool rtu = bus.Kind == LogicKind.Modbus;
        double gap = (1 + bus.Bits + (bus.Parity != 0 ? 1 : 0) + bus.Stops) * (double)capture.Rate / bus.Baud * plan.GapChars;
        int start = 0;
        bool binary = false;
        for (int i = 0; i < data.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (i + 1 < data.Count && data[i + 1].Start - data[i].End < gap && i - start < 4095)
            {
                if (rtu || !plan.SplitLines || binary || data[i].Value != 10) continue;
                // LF is a delimiter only for text. A binary burst can contain
                // any number of embedded CR/LF pairs, even without a profile.
                binary = !UartText.Decode(data.GetRange(start, i + 1 - start).ToArray(), bus.TextEncoding).Readable;
                if (binary) continue;
            }
            var part = data.GetRange(start, i + 1 - start);
            start = i + 1;
            binary = false;
            if (!rtu) { emit("UART", bus.A, part, "", null); continue; }
            var raw = part.Select(b => b.Value).ToArray();
            string? error = raw.Length is < 4 or > 256 ? "RTU 长度错误" :
                !Checksums.Calculate(raw.AsSpan(0, raw.Length - 2), Checksum.Modbus).AsSpan().SequenceEqual(raw.AsSpan(^2))
                    ? "CRC 错误" : raw[1] >= 128 ? "异常应答" : null;
            string label = raw.Length < 2 ? "" : $"站号 {raw[0]} · 功能 0x{raw[1]:X2}";
            if (raw.Length == 5 && raw[1] >= 128) label += $" · 异常码 {raw[2]:X2}";
            else if (raw.Length == 8 && raw[1] is 1 or 2 or 3 or 4 or 5 or 6 or 15 or 16)
                label += $" · 地址 {raw[2] * 256 + raw[3]} · {(raw[1] is 5 or 6 ? "值" : "数量")} {raw[4] * 256 + raw[5]}";
            emit("RTU", bus.A, part, label, error);
        }
    }

    private static void Spi(LogicCapture capture, LogicBus bus, Sink emit, CancellationToken token)
    {
        if (bus.Mode is < 0 or > 3 || bus.B < 0 && bus.C < 0) throw new ArgumentException("请选择 SPI 数据线和模式。");
        var clk = capture.Channel(bus.A);
        var mosi = bus.B < 0 ? null : capture.Channel(bus.B);
        var miso = bus.C < 0 ? null : capture.Channel(bus.C);
        var cs = bus.Select < 0 ? null : capture.Channel(bus.Select);
        bool rising = bus.Mode is 0 or 3;
        int previous = -1, bits = 0, output = 0, input = 0;
        long start = 0;
        var tx = new List<LogicSymbol>();
        var rx = new List<LogicSymbol>();
        void Flush()
        {
            string? issue = bits == 0 ? null : "末字节不完整";
            if (tx.Count != 0) emit("MOSI", bus.B, tx, $"SPI · {tx.Count} B", issue);
            if (rx.Count != 0) emit("MISO", bus.C, rx, $"SPI · {rx.Count} B", issue);
            tx.Clear(); rx.Clear(); bits = output = input = 0;
        }
        for (int i = clk.Initial == rising ? 1 : 0; i < clk.Edges.Length; i += 2)
        {
            if ((i & 4094) == 0) token.ThrowIfCancellationRequested();
            long t = clk.Edges[i];
            int transaction = cs?.After(t) ?? 0;
            if (transaction != previous) { Flush(); previous = transaction; }
            if (cs != null && cs.High(t) != bus.Invert) continue;
            if (bits == 0) start = t;
            int mask = 1 << (bus.Reverse ? bits : 7 - bits);
            if (mosi?.High(t) == true) output |= mask;
            if (miso?.High(t) == true) input |= mask;
            if (++bits < 8) continue;
            if (mosi != null) tx.Add(new(start, t + 1, (byte)output));
            if (miso != null) rx.Add(new(start, t + 1, (byte)input));
            bits = output = input = 0;
            if (cs == null && tx.Count + rx.Count >= 64) Flush();
        }
        Flush();
    }

    private static void I2c(LogicCapture capture, LogicBus bus, Sink emit, CancellationToken token)
    {
        var scl = capture.Channel(bus.A);
        var sda = capture.Channel(bus.B);
        int j = 0, bits = 0, value = 0;
        bool active = false;
        long start = 0;
        var data = new List<LogicSymbol>();
        void Flush(bool unfinished)
        {
            if (data.Count > 0)
            {
                bool read = (data[0].Value & 1) != 0;
                string label = $"0x{data[0].Value >> 1:X2} · {(read ? "读" : "写")} · {(data[^1].Nack ? "NACK" : "ACK")}";
                string? error = unfinished || bits > 1 ? "传输不完整" :
                    data[0].Nack || data.Take(data.Count - (read ? 1 : 0)).Any(b => b.Nack) ? "未应答" : null;
                emit("I²C", bus.B, data, label, error);
            }
            data.Clear(); bits = value = 0;
        }
        for (int i = 0; i <= sda.Edges.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            bool last = i == sda.Edges.Length;
            long end = last ? capture.Count : sda.Edges[i];
            if (!last && !scl.High(end)) continue;
            while (j < scl.Edges.Length && scl.Edges[j] < end)
            {
                if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                long t = scl.Edges[j++];
                if (!active || (scl.Initial ^ ((j & 1) != 0)) == false) continue;
                if (bits == 0) start = t;
                if (bits++ < 8) value = (value << 1) | (sda.High(t) ? 1 : 0);
                else { data.Add(new(start, t + 1, (byte)value, Nack: sda.High(t))); bits = value = 0; }
            }
            Flush(last);
            active = !sda.High(end);
        }
    }
}
