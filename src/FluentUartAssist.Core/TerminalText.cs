using System.Text;

namespace FluentUartAssist.Core;

// Pre-1.4.9 settings always wrote the old Grouped default. Only a saved Layout overrides Compact.
public enum LogLayout { Compact, Grouped }

public sealed record TerminalStyle(string Latin = "Consolas", string Chinese = "Microsoft YaHei UI",
    int Size = 14, bool Escaped = false, bool Labels = true, LogLayout Layout = LogLayout.Compact, bool FullDate = true)
{
    public TerminalStyle Validated()
    {
        static bool Valid(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 64
            && !name.Any(char.IsControl) && name.IndexOfAny([',', '#', '/', '\\', ':']) < 0;
        return this with
        {
            Latin = Valid(Latin) ? Latin : "Consolas",
            Chinese = Valid(Chinese) ? Chinese : "Microsoft YaHei UI",
            Layout = Enum.IsDefined(Layout) ? Layout : LogLayout.Compact,
            Size = Math.Clamp(Size, 10, 30)
        };
    }

    public static bool IsCjk(char ch) => ch is >= '\u2e80' and <= '\u9fff' or >= '\uf900' and <= '\ufaff'
        or >= '\ufe30' and <= '\ufe4f' or >= '\uff01' and <= '\uffef';
}

// Positions are UTF-16 offsets in a RichEdit document, where a paragraph occupies one CR.
public readonly record struct LogFragment(string Text, int TimeStart, int LabelStart, int BodyStart, Direction Direction)
{
    public static LogFragment Empty => new("", 0, 0, 0, Direction.RX);
}

public sealed class TerminalText(WireFormat format, Charset charset, bool timestamp, TerminalStyle style, Direction? filter)
{
    private readonly TrafficFormatter _formatter = new(format, charset, style.Escaped);
    private bool _lineStart = true;
    private int? _pendingRxCr;
    private TrafficEntry? _previous;
    private DateTime _headingTime;

    public LogFragment Append(TrafficEntry entry)
    {
        if (filter != null && entry.Direction != filter) return LogFragment.Empty;
        string data = _formatter.Format(entry);
        if (data.Length == 0) return LogFragment.Empty;
        bool sameStream = _previous?.Session == entry.Session && _previous.Direction == entry.Direction;
        bool continuous = sameStream && entry.Direction == Direction.RX &&
            (!style.Labels || (entry.Time - _previous!.Time).TotalMilliseconds < 250);
        bool flow = format == WireFormat.Text && !style.Escaped;
        if (flow)
        {
            // CRLF split between two serial reads must not introduce a blank line.
            if (entry.Direction == Direction.RX)
            {
                if (_pendingRxCr == entry.Session && data[0] == '\n') data = data[1..];
                _pendingRxCr = data.EndsWith('\r') ? entry.Session : null;
            }
            if (data.Length == 0) return LogFragment.Empty;
            data = data.ReplaceLineEndings("\r");
            if (sameStream && entry.Direction == Direction.RX && data.StartsWith('\r')) continuous = true;
        }
        var output = new StringBuilder(data.Length + 34);
        if (!_lineStart && (!flow || !continuous)) output.Append('\r');
        int time = output.Length;
        // One heading per burst, even when CRLF-delimited replies span many device reads.
        bool grouped = style.Labels && style.Layout == LogLayout.Grouped;
        bool sameGroup = grouped && flow && continuous &&
            (entry.Time - _previous!.Time).TotalMilliseconds < 250 &&
            (entry.Time - _headingTime).TotalSeconds < 1;
        bool prefix = style.Labels && (_lineStart || output.Length > 0) && !sameGroup;
        if (prefix && timestamp)
        {
            string pattern = style.FullDate ? "yyyy-MM-dd HH:mm:ss.fff" : "HH:mm:ss.fff";
            output.Append(entry.Time.ToString(pattern, System.Globalization.CultureInfo.InvariantCulture)).Append("   ");
        }
        int label = output.Length;
        if (prefix)
        {
            _headingTime = entry.Time;
            output.Append(entry.Direction == Direction.RX ? "↙ RX" : "↗ TX");
            output.Append(grouped ? "\r" : "   ");
        }
        int body = output.Length;
        output.Append(data);
        _lineStart = data.EndsWith('\r');
        _previous = entry;
        return new(output.ToString(), time, label, body, entry.Direction);
    }

    public static int InputLines(string text)
    {
        int count = 0;
        foreach (var _ in text.AsSpan().EnumerateLines()) count++;
        return Math.Max(1, count);
    }

    public static string ClipboardText(string text) => text.ReplaceLineEndings("\r\n");

    public static List<int> Matches(string text, string query, bool exactCase)
    {
        List<int> hits = [];
        if (query.Length == 0) return hits;
        var comparison = exactCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int pos = 0;
        while ((pos = text.IndexOf(query, pos, comparison)) >= 0)
        {
            hits.Add(pos);
            pos += query.Length;
        }
        return hits;
    }
}
