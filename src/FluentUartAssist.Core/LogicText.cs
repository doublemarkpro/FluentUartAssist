using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LogicRadix { Auto, Ascii, Hex, Decimal, Binary, Octal }

public static class LogicText
{
    public static string Classify(LogicSymbol[] symbols)
    {
        if (symbols.Any(b => b.Error != null || b.Value is not (>= 32 and <= 126 or 9 or 10 or 13)))
            return "HEX";
        int i = 0;
        while (i < symbols.Length && symbols[i].Value <= 32) i++;
        return i + 1 < symbols.Length && symbols[i].Value is 65 or 97 && symbols[i + 1].Value is 84 or 116
            ? "AT" : "ASCII";
    }

    public static LogicRadix Resolve(LogicFrame frame)
    {
        if (frame.Format != LogicRadix.Auto) return frame.Format;
        if (frame.Category is "AT" or "ASCII") return LogicRadix.Ascii;
        if (frame.Bus != "UART" || frame.Category is "协议" or "HEX") return LogicRadix.Hex;
        return frame.Text.Any(c => char.IsControl(c) || c == '�') ? LogicRadix.Hex : LogicRadix.Auto;
    }

    public static string Symbol(byte b, LogicRadix format) => format switch
    {
        LogicRadix.Ascii or LogicRadix.Auto => b switch
        {
            0 => "␀", 9 => "⇥", 10 => "␊", 13 => "␍", 32 => "␠",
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
        if (format == LogicRadix.Auto)
            return Encoding.UTF8.GetString(frame.Symbols.Take(count).Select(x => x.Value).ToArray())
                .Replace('\0', '·').Replace("\r", "␍").Replace("\n", "␊");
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
