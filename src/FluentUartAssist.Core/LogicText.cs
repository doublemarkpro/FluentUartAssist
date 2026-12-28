using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LogicRadix { Auto, Ascii, Hex, Decimal, Binary, Octal }

public enum LogicCopyFormat { Rows, Data, Hex }

// Index belongs to the filtered view. Frames from different buses can have the same start time.
public readonly record struct LogicLine(int Index, string Time, string Source, LogicFrame Frame)
{
    public string Describe(int limit)
    {
        var frame = Frame;
        string detail = frame.Meaning != "" ? frame.Meaning + "   " : "";
        if (frame.Category != "") detail = frame.Category + "  ·  " + detail;
        if (frame.Status != "正常") detail = "⚠ " + frame.Status + "   " + detail;
        if (frame.ResponseMs is double ms) detail += $"+{ms:0.###} ms   ";
        return LogicText.SingleLine(detail) + LogicText.Render(frame, limit);
    }

    public static string Copy(IEnumerable<LogicLine> lines, LogicCopyFormat format)
    {
        return string.Join("\r\n", lines.OrderBy(line => line.Index).Select(line => format switch
        {
            LogicCopyFormat.Data => LogicText.Render(line.Frame, int.MaxValue),
            LogicCopyFormat.Hex => Packet.FormatHex(line.Frame.Bytes),
            _ => $"{line.Time}\t{LogicText.SingleLine(line.Source)}\t{line.Describe(int.MaxValue)}"
        }));
    }
}

public static class LogicText
{
    public static string SingleLine(string text) =>
        text.Replace("\r", @"\r").Replace("\n", @"\n").Replace("\t", @"\t");

    public static string Classify(LogicSymbol[] symbols) => UartText.Decode(symbols, LogicEncoding.Auto).Category;

    public static LogicRadix Resolve(LogicFrame frame)
    {
        if (frame.Format != LogicRadix.Auto) return frame.Format;
        if (frame.Category == "HEX") return LogicRadix.Hex;
        return frame.Uart is { Readable: true } ? LogicRadix.Auto : LogicRadix.Hex;
    }

    public static string Symbol(byte b, LogicRadix format) => format switch
    {
        LogicRadix.Ascii or LogicRadix.Auto => b switch
        {
            0 => @"\0", 9 => @"\t", 10 => @"\n", 13 => @"\r", 32 => "SP",
            >= 33 and <= 126 => ((char)b).ToString(),
            _ => $"\\x{b:X2}"
        },
        LogicRadix.Decimal => b.ToString(CultureInfo.InvariantCulture),
        LogicRadix.Binary => b.ToString("B8", CultureInfo.InvariantCulture),
        LogicRadix.Octal => Convert.ToString(b, 8).PadLeft(3, '0'),
        _ => b.ToString("X2", CultureInfo.InvariantCulture)
    };

    public static string Render(LogicFrame frame, int limit)
    {
        var format = Resolve(frame);
        int count = Math.Min(limit, frame.Symbols.Length);
        if (format == LogicRadix.Auto) return frame.Uart!.Preview(count);
        var result = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            byte b = frame.Symbols[i].Value;
            if (format != LogicRadix.Ascii && i != 0) result.Append(' ');
            if (format == LogicRadix.Ascii && b == 32) result.Append(' ');
            else result.Append(Symbol(b, format));
        }
        return result.ToString();
    }
}
