using System.Globalization;

namespace FluentUartAssist.Core;

public sealed record LogicField(DecodedValue Value, long Start, long End)
{
    public bool Located => End > Start;
}

public sealed class LogicReport(LogicCapture capture, LogicPlan plan, LogicFrame[] frames, PayloadField? field = null)
{
    public string TrialNotice { get; } = TrialChannels(plan, capture.Rate);
    private static string TrialChannels(LogicPlan plan, long rate)
    {
        var channels = plan.Buses.Where(bus => bus.IsTrial(rate)).Select(bus => bus.A).Distinct().ToArray();
        return channels.Length == 0 ? "" : $"CH{string.Join("/CH", channels)} 低采样试解    ·    ";
    }

    public bool Pending { get; init; }
    public string? Failure { get; init; }
    public string? EmptyReason => Failure != null ? "解码失败 · " + Failure :
        frames.Length != 0 ? null :
        capture.Channels.All(c => c.Edges.Length == 0) ? "所有通道均无跳变，请检查接线和采集区间。" :
        plan.Buses.Length == 0 ? "请先添加解码器。" :
        Pending ? "尚未解析，请核对通道和参数后点击「立即解析」。" :
        plan.Buses.All(b => capture.Channel(b.A).Edges.Length == 0) ? "所选信号或时钟无跳变，请更换通道。" :
        "没有解出完整报文，请检查信号、速率和协议设置。";

    // A new acquisition inherits compatible settings, never decoded data or a speculative bus.
    public static LogicReport Prepare(LogicCapture data, LogicReport? previous = null)
    {
        if (previous != null && previous.Plan.Buses.All(b =>
            (b.Kind is not (LogicKind.Uart or LogicKind.Modbus) || LogicSerialRate.CanDecode(data.Rate, b.Baud)) &&
            b.Pins.All(id => data.Channels.Any(c => c.Id == id))))
            return new(data, previous.Plan, [], previous.Field) { Pending = true };
        return new(data, new(data.Buses), []) { Pending = true };
    }

    public LogicReport Decode(CancellationToken token = default, FrameSpec? uartFraming = null)
    {
        token.ThrowIfCancellationRequested();
        if (plan.Buses.Length == 0) return this;
        try { return new(capture, plan, LogicDecoder.Decode(capture, plan, token, uartFraming), field); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            return new(capture, plan, [], field) { Failure = ex.Message };
        }
    }

    public LogicReport WithoutDecoder(int index)
    {
        var buses = plan.Buses.ToList();
        buses.RemoveAt(index);
        if (buses.Count == 0) return new(capture, new([]), []) { Pending = true };
        bool Serial(int pin) => buses.Any(b => b.A == pin && b.Kind is LogicKind.Uart or LogicKind.Modbus);
        bool pair = Serial(plan.Tx) && Serial(plan.Rx);
        bool mixed = plan.Mixed && buses.Any(b => b.Kind == LogicKind.Uart);
        bool protocol = buses.Any(b => b.UseProtocol && b.Kind != LogicKind.Modbus && (!mixed || b.Kind == LogicKind.Uart));
        var remaining = plan with { Buses = buses.ToArray(), Tx = pair ? plan.Tx : -1, Rx = pair ? plan.Rx : -1,
            Protocol = protocol ? plan.Protocol : null, Mixed = mixed && protocol };
        return new(capture, remaining, [], field) { Pending = true };
    }

    public LogicFrame[] Frames => frames;
    public LogicPlan Plan => plan;
    public PayloadField? Field => @field;

    public LogicReport WithEncoding(int channel, LogicEncoding mode, CancellationToken token = default)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var buses = plan.Buses.ToArray();
        int index = Array.FindIndex(buses, b => b.Kind == LogicKind.Uart && b.A == channel);
        if (index < 0) throw new ArgumentException("未找到 UART 解码器。");
        buses[index] = buses[index] with { TextEncoding = mode };
        var revised = new LogicFrame[frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var f = frames[i];
            revised[i] = f.Channel == channel && f.Uart != null ? f.DecodeText(mode, plan.Mixed) : f;
        }
        return new(capture, plan with { Buses = buses }, revised, @field);
    }

    public IEnumerable<DecodedValue> Fields(LogicFrame frame, WireDisplay display)
    {
        if (frame.Protocol is { Valid: true } wire && plan.Protocol != null)
        {
            int index = 0;
            foreach (var f in plan.Protocol.Fields.Concat(wire.Layout?.Fields ?? []))
                yield return f.Show(wire.Values[index++], wire.Bytes, display);
        }
        else if (field != null)
        {
            var data = frame.Bytes;
            yield return field.ByteOffset + field.Size > data.Length ?
                new(field.Name, field.Format, "—", "—", field.Unit, "长度不足", null) :
                field.Show(field.Decode(data), data, display);
        }
    }

    public IEnumerable<LogicField> LocateFields(LogicFrame frame, WireDisplay display)
    {
        PayloadField[] layout;
        int[]? wire = null;
        if (frame.Protocol is { Valid: true } packet && plan.Protocol is { } spec)
        {
            layout = [.. spec.Fields, .. packet.Layout?.Fields ?? []];
            if (spec.Escaped)
            {
                // Map decoded boundaries back to captured bytes, including escape prefixes.
                wire = new int[packet.Bytes.Length + 1];
                for (int i = 0; i < packet.Bytes.Length; i++)
                {
                    int index = wire[i];
                    wire[i + 1] = index + (i >= spec.Header.Length && frame.Symbols[index].Value == 0x7D ? 2 : 1);
                }
            }
        }
        else if (field != null) layout = [field];
        else yield break;
        int n = 0;
        foreach (var value in Fields(frame, display))
        {
            var f = layout[n++];
            int from = f.ByteOffset, to = from + f.Size;
            if (to > (wire?.Length - 1 ?? frame.Symbols.Length) || value.Status == "长度不足")
            {
                yield return new(value, 0, 0);
                continue;
            }
            if (wire != null) (from, to) = (wire[from], wire[to]);
            yield return new(value, frame.Symbols[from].Start, frame.Symbols[to - 1].End);
        }
    }

    public IEnumerable<LogicFrame> Filter(long start, long end, int pin, bool errors, string search,
        CancellationToken token = default, WireDisplay display = WireDisplay.Default)
    {
        var terms = search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Keep runs of space-separated hex bytes contiguous, even in combined queries.
        var queries = new List<string>();
        bool wasByte = false;
        foreach (string term in terms)
        {
            bool isByte = term.Length == 2 && term.All(Uri.IsHexDigit);
            if (isByte && wasByte) queries[^1] += " " + term;
            else queries.Add(term);
            wasByte = isByte;
        }
        var patterns = new Dictionary<string, byte[]>();
        foreach (string term in queries)
        {
            string digits = term.Replace(" ", "");
            if (digits.Length % 2 == 0 && digits.All(Uri.IsHexDigit))
                patterns[term] = Convert.FromHexString(digits);
        }
        foreach (var f in frames)
        {
            token.ThrowIfCancellationRequested();
            if (f.Start >= end) yield break;
            if (f.Start < start || f.End > end || pin >= 0 && pin != f.Channel || errors && f.Status == "正常") continue;
            if (queries.Count == 0) { yield return f; continue; }
            string? text = null, shown = null;
            byte[]? bytes = null;
            DecodedValue[]? values = null;
            bool Matches(string term)
            {
                const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
                if (term.StartsWith("ch:", comparison))
                {
                    string id = term[3..];
                    return id.Equals($"CH{f.Channel}", comparison) || id.Equals($"D{f.Channel}", comparison) ||
                        id == f.Channel.ToString();
                }
                if (term.StartsWith("type:", comparison))
                    return term[5..].Equals(f.Category, comparison) || term[5..].Equals(f.Bus, comparison) ||
                        f.Uart != null && term[5..].Equals(f.Uart.Label, comparison);
                bool Match(string s) => s.Contains(term, comparison);
                if (Match(f.Meaning) || Match(f.Status) || Match(f.Source) || Match(f.Category) || Match(text ??= f.Text)) return true;
                if (patterns.TryGetValue(term, out var pattern) && (bytes ??= f.Bytes).AsSpan().IndexOf(pattern) >= 0)
                    return true;
                if (f.Format != LogicRadix.Auto && Match(shown ??= LogicText.Render(f, f.Symbols.Length))) return true;
                return (values ??= Fields(f, display).ToArray()).Any(v => Match(v.Name) || Match(v.Text) || Match(v.Name + "=" + v.Text));
            }
            if (queries.All(Matches)) yield return f;
        }
    }

    public void WriteCsv(TextWriter output, IEnumerable<LogicFrame> rows, WireDisplay display, CancellationToken token)
    {
        static string Cell(string text)
        {
            if (text.TrimStart() is [ '=' or '+' or '-' or '@', .. ]) text = "'" + text;
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
        static string Number(double? ms) => ms?.ToString("0.######", CultureInfo.InvariantCulture) ?? "";
        var trialPins = plan.Buses.Where(bus => bus.IsTrial(capture.Rate)).Select(bus => bus.A).ToHashSet();
        output.WriteLine("起始(ms),结束(ms),通道,协议,状态,首应答(ms),原始HEX,文本,含义,字段,类型,显示内容,文本编码");
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string fields = string.Join(" | ", Fields(row, display).Select(v => $"{v.Name}={v.Text}{v.Unit} ({v.Status})"));
            string status = row.Bus is "UART" or "RTU" && trialPins.Contains(row.Channel)
                ? row.Status + " · 低采样试解" : row.Status;
            output.WriteLine(string.Join(",", Number(capture.Ms(row.Start)), Number(capture.Ms(row.End)),
                Cell(capture.Channel(row.Channel).Label), row.Bus, status, Number(row.ResponseMs),
                Cell(Packet.FormatHex(row.Bytes)), Cell(row.Text), Cell(row.Meaning), Cell(fields),
                Cell(row.Category), Cell(LogicText.Render(row, row.Symbols.Length)), Cell(row.Uart?.Label ?? "")));
        }
    }
}
