using System.Globalization;

namespace FluentUartAssist.Core;

public sealed record LogicField(DecodedValue Value, long Start, long End)
{
    public bool Located => End > Start;
}

public sealed class LogicReport(LogicCapture capture, LogicPlan plan, LogicFrame[] frames, PayloadField? field = null)
{
    public bool Pending { get; init; }
    public string? Failure { get; init; }
    public string? EmptyReason => Failure != null ? "解码失败 · " + Failure :
        capture.Channels.All(c => c.Edges.Length == 0) ? "所有通道均无跳变，请检查接线和采集区间。" :
        Pending ? "尚未解析，请核对通道和参数后点击「立即解析」。" :
        frames.Length != 0 ? null :
        plan.Buses.All(b => capture.Channel(b.A).Edges.Length == 0) ? "所选信号或时钟无跳变，请更换通道。" :
        "没有解出完整报文，请检查信号、速率和协议设置。";

    // A proposed bus is not evidence of a successful decode.
    public static LogicReport Inspect(LogicCapture data, LogicReport? previous, bool live, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        bool reuse = live && previous != null && previous.Plan.Buses.SelectMany(b => b.Pins)
            .All(id => data.Channels.Any(c => c.Id == id));
        var plan = reuse ? previous!.Plan : new LogicPlan(data.Buses.Length > 0 ? data.Buses :
            [new(LogicKind.Uart, data.Channels.MaxBy(c => c.Edges.Length)!.Id,
                Baud: (int)Math.Clamp(data.Rate / 4, 1, 115200))]);
        if (live && !reuse) return new(data, plan, []) { Pending = true };
        var field = reuse ? previous!.Field : null;
        try { return new(data, plan, LogicDecoder.Decode(data, plan, token), field); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            return new(data, plan, [], field) { Failure = ex.Message };
        }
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
        output.WriteLine("起始(ms),结束(ms),通道,协议,状态,首应答(ms),原始HEX,文本,含义,字段,类型,显示内容,文本编码");
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string fields = string.Join(" | ", Fields(row, display).Select(v => $"{v.Name}={v.Text}{v.Unit} ({v.Status})"));
            output.WriteLine(string.Join(",", Number(capture.Ms(row.Start)), Number(capture.Ms(row.End)),
                Cell(capture.Channel(row.Channel).Label), row.Bus, row.Status, Number(row.ResponseMs),
                Cell(Packet.FormatHex(row.Bytes)), Cell(row.Text), Cell(row.Meaning), Cell(fields),
                Cell(row.Category), Cell(LogicText.Render(row, row.Symbols.Length)), Cell(row.Uart?.Label ?? "")));
        }
    }
}
