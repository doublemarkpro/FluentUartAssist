using System.Text;

namespace FluentUartAssist.Core;

// Apply a batch in a single WinUI call. Styling each range separately repeatedly re-lays out the document.
public static class TerminalRtf
{
    public static string Build(IEnumerable<LogFragment> fragments, TerminalStyle style,
        uint ink, uint muted, uint receive, uint transmit)
    {
        var rtf = new StringBuilder(4096);
        void Color(uint rgb) => rtf.Append(@"\red").Append((rgb >> 16) & 255)
            .Append(@"\green").Append((rgb >> 8) & 255).Append(@"\blue").Append(rgb & 255).Append(';');
        void Encode(ReadOnlySpan<char> text, bool content = false)
        {
            bool han = false;
            foreach (char ch in text)
            {
                if (content && TerminalStyle.IsCjk(ch) != han)
                {
                    han = !han;
                    rtf.Append(han ? @"\f1 " : @"\f0 ");
                }
                switch (ch)
                {
                    case '\\': case '{': case '}': rtf.Append('\\').Append(ch); break;
                    case '\r': rtf.Append(@"\par "); break;
                    case '\t': rtf.Append(@"\tab "); break;
                    case >= ' ' and <= '~': rtf.Append(ch); break;
                    default: rtf.Append(@"\u").Append(unchecked((short)ch)).Append('?'); break;
                }
            }
            if (han) rtf.Append(@"\f0 ");
        }

        // WinUI's RTF reader treats Unicode control words in the font table as document
        // text. Use code-page escapes for localized family names, never raw RTF syntax.
        void Family(int index, string name)
        {
            rtf.Append(@"{\f").Append(index).Append(@"\fnil\fcharset")
                .Append(index == 1 || name.Any(c => c > 127) ? 134 : 0).Append(' ');
            foreach (byte value in Charset.Gbk.EncodingFor().GetBytes(name.Replace(";", "")))
            {
                if (value is >= 32 and < 127 && value is not (92 or 123 or 125)) rtf.Append((char)value);
                else rtf.Append(@"\'").Append(value.ToString("x2"));
            }
        }
        rtf.Append(@"{\rtf1\ansi\ansicpg936\deff0\uc1{\fonttbl");
        Family(0, style.Latin);
        rtf.Append(";}");
        Family(1, style.Chinese);
        rtf.Append(@";}}{\colortbl;");
        Color(ink);
        Color(muted);
        Color(receive);
        Color(transmit);
        rtf.Append(@"}\pard\plain\f0\cf1\fs").Append((style.Size * 3 + 1) / 2).Append(' ');
        foreach (var part in fragments)
        {
            if (part.Text.Length == 0) continue;
            Encode(part.Text.AsSpan(0, part.TimeStart));
            bool grouped = style.Grouped && style.Labels;
            if (grouped && part.BodyStart > part.LabelStart) rtf.Append(@"\pard\sb90 ");
            if (part.LabelStart > part.TimeStart)
            {
                rtf.Append(@"\cf2 ");
                Encode(part.Text.AsSpan(part.TimeStart, part.LabelStart - part.TimeStart));
            }
            if (part.BodyStart > part.LabelStart)
            {
                rtf.Append(part.Direction == Direction.RX ? @"\cf3 " : @"\cf4 ");
                if (grouped) rtf.Append(@"\b ");
                Encode(part.Text.AsSpan(part.LabelStart, part.BodyStart - part.LabelStart));
                rtf.Append(grouped ? @"\b0 " : @"\cf1 ");
            }
            if (grouped)
            {
                rtf.Append(@"\pard\li180 ");
                rtf.Append(part.Direction == Direction.RX ? @"\cf3 " : @"\cf4 ");
            }
            Encode(part.Text.AsSpan(part.BodyStart), true);
        }
        return rtf.Append('}').ToString();
    }
}
