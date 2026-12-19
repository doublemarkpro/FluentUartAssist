using System.Text;
using System.Text.Unicode;

namespace FluentUartAssist.Core;

public enum LogicEncoding { Auto, Utf8, Gbk }

// Decoding is per raw UART frame. Protocol frames and their original symbols never
// pass through a text codec, even when a user forces the channel's text encoding.
public sealed class UartText
{
    public LogicEncoding Mode { get; }
    public string Label { get; }
    public string Text { get; }
    public string Category { get; }
    public bool Readable => Label != "HEX";
    public string Raw { get; }
    public string LineEnding => Raw.EndsWith("\r\n", StringComparison.Ordinal) ? "CRLF" :
        Raw.EndsWith('\r') ? "CR" : Raw.EndsWith('\n') ? "LF" : "";
    private readonly int _length, _preamble;

    private UartText(LogicEncoding mode, string label, string raw, int length, int preamble = 0)
    {
        Mode = mode;
        Label = label;
        Raw = raw;
        _length = length;
        _preamble = preamble;
        Text = LogicText.SingleLine(raw);
        Category = raw.AsSpan().TrimStart().StartsWith("AT", StringComparison.OrdinalIgnoreCase) ? "AT" : label;
    }

    public static UartText Decode(LogicSymbol[] symbols, LogicEncoding mode)
    {
        UartText Binary() => new(mode, "HEX", "", symbols.Length);
        Span<byte> bytes = symbols.Length <= 256 ? stackalloc byte[symbols.Length] : new byte[symbols.Length];
        bool ascii = true;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = symbols[i].Value;
            if (symbols[i].Error != null || b is < 32 and not (9 or 10 or 13) or 127) return Binary();
            bytes[i] = b;
            ascii &= b < 128;
        }
        if (ascii) return new(mode, "ASCII", Encoding.ASCII.GetString(bytes), bytes.Length);

        static bool Printable(string s) => s.Length > 0 && !s.Any(c =>
            c is '\uFFFD' or >= '\uE000' and <= '\uF8FF' || char.IsControl(c) && c is not ('\r' or '\n' or '\t'));

        if (mode != LogicEncoding.Gbk && Utf8.IsValid(bytes))
        {
            int bom = bytes.StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            string text = Encoding.UTF8.GetString(bytes[bom..]);
            if (Printable(text)) return new(mode, "UTF-8", text, bytes.Length, bom);
        }
        if (mode != LogicEncoding.Utf8)
        {
            // CP936 covers GB2312. Reject truncated sequences and private-use mappings
            // instead of silently inserting replacement characters into binary data.
            try
            {
                string text = Charset.Gbk.EncodingFor(true).GetString(bytes);
                if (Printable(text)) return new(mode, "GBK", text, bytes.Length);
            }
            catch (DecoderFallbackException) { }
        }
        return Binary();
    }

    // Keep byte coordinates for the waveform and avoid cutting a multi-byte
    // character in the middle at a preview boundary.
    public IEnumerable<(int Offset, int Length, Rune Character)> Characters()
    {
        int offset = _preamble;
        foreach (var rune in Raw.EnumerateRunes())
        {
            int length = Label == "GBK" ? (rune.IsAscii || rune.Value == 0x20AC ? 1 : 2) : rune.Utf8SequenceLength;
            yield return (offset, length, rune);
            offset += length;
        }
    }

    public string Preview(int bytes)
    {
        if (bytes >= _length) return Text;
        int chars = 0;
        foreach (var (offset, length, rune) in Characters())
        {
            if (offset + length > bytes) break;
            chars += rune.Utf16SequenceLength;
        }
        return LogicText.SingleLine(Raw[..chars]);
    }
}
