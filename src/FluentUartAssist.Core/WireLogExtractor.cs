using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record WireExtraction(int Valid, int CheckFailed, int InvalidLength, int Incomplete, int IgnoredCharacters);

// A paste is a finite capture. It must never consume a pending serial/HEX fragment.
public static partial class WireLogExtractor
{
    public const int MaxCharacters = 196608;

    public static WireExtraction Extract(FrameSpec spec, string text, DateTime time,
        Action<WireFrame> emit, CancellationToken token = default)
    {
        if (text.Length > MaxCharacters) throw new ArgumentException($"单次最多提取 {MaxCharacters} 个字符。");
        token.ThrowIfCancellationRequested();
        var capture = new Capture(spec, time, emit, token);
        int line = 0;
        foreach (var content in text.AsSpan().EnumerateLines())
            capture.ReadLine(content, ++line);
        return capture.Finish();
    }

    // Consume whole ASCII words, never the hex-looking letters inside "DEBUG" or "read".
    // Match timestamps before their individual numbers. Commas, spaces and colons
    // between bytes are separators. Other prose terminates a run of hex tokens.
    [GeneratedRegex(
        @"\d{4}[-/]\d{1,2}[-/]\d{1,2}T?|(?<!:)\[?\d{1,2}:\d{2}:\d{2}(?:[.,]\d+|:\d{3})?(?!:)\]?|" +
        @"接收(?:数据)?|发送(?:数据)?|收←|发→|" +
        @"(?:len(?:gth)?|长度)\s*[:=：]\s*\d+|\d+\s*(?:bytes?\b|字节)|\(\d+\s*(?:bytes?|B)?\)|" +
        @"\\x[0-9a-f]{2}|[a-z0-9_]+|[^\s,，;；:：\-\[\]<>↙↗◆◇]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    private readonly record struct Origin(int Line, int Characters);

    private sealed class Capture(FrameSpec spec, DateTime time, Action<WireFrame> emit, CancellationToken token)
    {
        private readonly WireParser _parser = new(spec);
        private readonly List<byte> _data = [];
        private readonly List<Origin> _origins = [];
        private Direction? _direction;
        private int _valid, _checkFailed, _invalidLength, _incomplete, _ignored;

        public void ReadLine(ReadOnlySpan<char> line, int number)
        {
            token.ThrowIfCancellationRequested();
            foreach (var c in line) if (!char.IsWhiteSpace(c)) _ignored++;
            bool continuation = true;
            int start = _data.Count;
            foreach (var part in Tokens().EnumerateMatches(line))
            {
                var word = line.Slice(part.Index, part.Length);
                if (AppendHex(word, number)) continue;
                EndRun(start, continuation);
                var direction = ReadDirection(word);
                if (direction != null)
                {
                    if (_direction != null && _direction != direction) Flush();
                    _direction = direction;
                }
                // A bare continuation line or a recognized log prefix may extend a
                // split packet. Arbitrary assignments like "adc=1234" may not.
                continuation = direction != null || IsLogPrefix(word);
                start = _data.Count;
            }
            EndRun(start, continuation);
        }

        private static bool IsLogPrefix(ReadOnlySpan<char> word)
        {
            if (word.Length < 2) return false;
            if (word.Equals("HEX", StringComparison.OrdinalIgnoreCase)) return true;
            // Time/date, byte count, or a named length. The tokenizer groups these
            // separators with metadata only, never with ordinary words.
            return word[0] is '[' or '(' || word.ContainsAny(":=：/-") ||
                word.EndsWith("byte", StringComparison.OrdinalIgnoreCase) ||
                word.EndsWith("bytes", StringComparison.OrdinalIgnoreCase) || word.EndsWith("字节");
        }

        private static Direction? ReadDirection(ReadOnlySpan<char> word)
        {
            if (word is "接收" or "接收数据" or "收←" || word.Equals("RX", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("RXD", StringComparison.OrdinalIgnoreCase) || word.Equals("RECV", StringComparison.OrdinalIgnoreCase))
                return Direction.RX;
            if (word is "发送" or "发送数据" or "发→" || word.Equals("TX", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("TXD", StringComparison.OrdinalIgnoreCase) || word.Equals("SEND", StringComparison.OrdinalIgnoreCase))
                return Direction.TX;
            return null;
        }

        private bool AppendHex(ReadOnlySpan<char> word, int line)
        {
            int prefix = word.Length >= 2 && word[0] is '0' or '\\' && word[1] is 'x' or 'X' ? 2 : 0;
            var digits = word[prefix..];
            if (digits.IsEmpty || digits.Length % 2 != 0 || !digits.ContainsOnlyHexDigits()) return false;
            for (int i = 0; i < digits.Length; i += 2)
            {
                _data.Add((byte)((Digit(digits[i]) << 4) | Digit(digits[i + 1])));
                _origins.Add(new(line, i == 0 ? prefix + 2 : 2));
            }
            return true;

            static int Digit(char c) => c <= '9' ? c - '0' : (c | 32) - 'a' + 10;
        }

        private void EndRun(int start, bool continuation)
        {
            if (start == _data.Count) return;
            var run = CollectionsMarshal.AsSpan(_data)[start..];
            // With no checksum, a short record could appear valid by stealing the
            // beginning of the next record. Honor a fresh header at a run boundary.
            if (start > 0 && spec.Check == "" && spec.WordCheck == null && run.StartsWith(spec.Header))
            {
                Flush(start);
                return;
            }
            if (continuation) return;
            if (run.IndexOf(spec.Header.AsSpan()) >= 0) return;
            // Even a header may wrap onto the next line.
            for (int n = Math.Min(run.Length, spec.Header.Length - 1); n > 0; n--)
                if (run.EndsWith(spec.Header.AsSpan(0, n))) return;
            _data.RemoveRange(start, run.Length);
            _origins.RemoveRange(start, run.Length);
        }

        private void Flush() => Flush(_data.Count);

        private void Flush(int count)
        {
            if (count == 0) return;
            WireFrame? rejected = null;
            int from = 0, until = 0;
            // A corrupt length can overlap the next real frame. Charge each source
            // byte once, and show only the fragment before the recovered header.
            void FinishRejected(int next)
            {
                if (rejected == null) return;
                int end = Math.Min(next, until);
                if (end < until || rejected.Status == "帧不完整")
                {
                    var bytes = CollectionsMarshal.AsSpan(_data)[from..end];
                    rejected = rejected with { Bytes = PartialBytes(bytes), Status = "帧不完整" };
                }
                Report(rejected, from, end);
                rejected = null;
            }

            _parser.FeedLocated(CollectionsMarshal.AsSpan(_data)[..count], time, (frame, offset, length) =>
            {
                token.ThrowIfCancellationRequested();
                FinishRejected(offset);
                if (frame.Valid) Report(frame, offset, offset + length);
                else
                {
                    rejected = frame;
                    from = offset;
                    until = frame.Status == "帧不完整" ? count : offset + length;
                }
            }, endOfCapture: true);
            FinishRejected(count);
            _parser.ResetPending();
            _data.RemoveRange(0, count);
            _origins.RemoveRange(0, count);
        }

        private byte[] PartialBytes(ReadOnlySpan<byte> raw)
        {
            if (!spec.Escaped) return raw.ToArray();
            var bytes = new List<byte>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
                bytes.Add(i >= spec.Header.Length && raw[i] == 0x7D && i + 1 < raw.Length
                    ? (byte)(raw[++i] ^ 0x20) : raw[i]);
            return bytes.ToArray();
        }

        private void Report(WireFrame frame, int start, int end)
        {
            for (int i = start; i < end; i++) _ignored -= _origins[i].Characters;
            if (frame.Valid) _valid++;
            else if (frame.Status == "校验失败") _checkFailed++;
            else if (frame.Status == "长度无效") _invalidLength++;
            else _incomplete++;
            emit(frame with { FirstLine = _origins[start].Line, LastLine = _origins[end - 1].Line });
        }

        public WireExtraction Finish()
        {
            Flush();
            return new(_valid, _checkFailed, _invalidLength, _incomplete, _ignored);
        }
    }

    private static bool ContainsOnlyHexDigits(this ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }
}
