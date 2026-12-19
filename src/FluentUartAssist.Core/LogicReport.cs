using System.Globalization;

namespace FluentUartAssist.Core;

public sealed class LogicReport(LogicCapture capture, LogicPlan plan, LogicFrame[] frames, PayloadField? field = null)
{
    public LogicFrame[] Frames => frames;
    public LogicPlan Plan => plan;
    public PayloadField? Field => @field;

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

    public IEnumerable<LogicFrame> Filter(long start, long end, int pin, bool errors, string search)
    {
        string query = search.Trim();
        foreach (var f in frames)
        {
            if (f.Start >= end) yield break;
            if (f.Start < start || f.End > end || pin >= 0 && pin != f.Channel || errors && f.Status == "正常") continue;
            bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (query.Length == 0 || Match(f.Meaning) || Match(f.Text) || Match(f.Status) || Match(f.Source)
                || Match(Packet.FormatHex(f.Bytes)) || Match(Convert.ToHexString(f.Bytes))
                || Fields(f, WireDisplay.Default).Any(v => Match(v.Name) || Match(v.Text))) yield return f;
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
        output.WriteLine("起始(ms),结束(ms),通道,协议,状态,首应答(ms),原始HEX,文本,含义,字段");
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string fields = string.Join(" | ", Fields(row, display).Select(v => $"{v.Name}={v.Text}{v.Unit} ({v.Status})"));
            output.WriteLine(string.Join(",", Number(capture.Ms(row.Start)), Number(capture.Ms(row.End)),
                Cell(capture.Channel(row.Channel).Label), row.Bus, row.Status, Number(row.ResponseMs),
                Cell(Packet.FormatHex(row.Bytes)), Cell(row.Text), Cell(row.Meaning), Cell(fields)));
        }
    }
}
