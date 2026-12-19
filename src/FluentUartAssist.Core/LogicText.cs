using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LogicRadix { Auto, Ascii, Hex, Decimal, Binary, Octal }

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
