using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public readonly record struct WireTextRange(int Start, int Length)
{
    public int End => Start + Length;
}

public sealed record WireExtraction(int Valid, int CheckFailed, int InvalidLength, int Incomplete, int IgnoredCharacters);

// A paste is a finite capture. It must never consume a pending serial/HEX fragment.
public static partial class WireLogExtractor
{
    public const int MaxCharacters = 196608;
    public const int MaxFileBytes = 8 * 1024 * 1024;

    public static (string Text, WireExtraction Summary) ExtractFile(FrameSpec spec, string path, DateTime time,
        Action<WireFrame> emit, CancellationToken token = default)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".txt" or ".log"))
            throw new ArgumentException("请选择一个 .txt 或 .log 日志文件。");
        token.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length is 0 or > MaxFileBytes) throw new InvalidDataException("日志不能为空，单个文件最大 8 MiB。");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Charset.Utf8.EncodingFor(true), true);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            try { text = Charset.Gbk.EncodingFor(true).GetString(bytes); }
            catch (DecoderFallbackException) { throw new InvalidDataException("日志编码无法识别，请另存为 UTF-8。"); }
        }
        if (text.Contains('\0') || string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("请使用非空的文本日志，支持 UTF-8、GBK 和带 BOM 的 UTF-16。");
        return (text, Scan(spec, text, time, emit, token));
    }

    public static WireExtraction Extract(FrameSpec spec, string text, DateTime time,
        Action<WireFrame> emit, CancellationToken token = default)
    {
        if (text.Length > MaxCharacters) throw new ArgumentException($"单次最多提取 {MaxCharacters} 个字符。");
        return Scan(spec, text, time, emit, token);
    }

    private static WireExtraction Scan(FrameSpec spec, string text, DateTime time, Action<WireFrame> emit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var capture = new Capture(spec, text, time, emit, token);
        int line = 0;
        foreach (var content in text.AsSpan().EnumerateLines())
        {
            text.AsSpan().Overlaps(content, out int offset);
            capture.ReadLine(content, ++line, offset);
        }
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

    private readonly record struct Origin(int Line, int Start, int Characters);

    private sealed class Capture(FrameSpec spec, string source, DateTime time, Action<WireFrame> emit, CancellationToken token)
    {
        private readonly WireParser _parser = new(spec);
        private readonly List<byte> _data = [];
        private readonly List<Origin> _origins = [];
        private Direction? _direction;
        private int _valid, _checkFailed, _invalidLength, _incomplete, _ignored;

        public void ReadLine(ReadOnlySpan<char> line, int number, int offset)
        {
            token.ThrowIfCancellationRequested();
            foreach (var c in line) if (!char.IsWhiteSpace(c)) _ignored++;
            bool continuation = true;
            int start = _data.Count;
            foreach (var part in Tokens().EnumerateMatches(line))
            {
                var word = line.Slice(part.Index, part.Length);
                if (AppendHex(word, number, offset + part.Index)) continue;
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

        private bool AppendHex(ReadOnlySpan<char> word, int line, int offset)
        {
            int prefix = word.Length >= 2 && word[0] is '0' or '\\' && word[1] is 'x' or 'X' ? 2 : 0;
            var digits = word[prefix..];
            if (digits.IsEmpty || digits.Length % 2 != 0 || !digits.ContainsOnlyHexDigits()) return false;
            for (int i = 0; i < digits.Length; i += 2)
            {
                _data.Add((byte)((Digit(digits[i]) << 4) | Digit(digits[i + 1])));
                _origins.Add(new(line, i == 0 ? offset : offset + prefix + i, i == 0 ? prefix + 2 : 2));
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
            _parser.FeedCapture(CollectionsMarshal.AsSpan(_data)[..count].ToArray(), time, Report, token);
            _data.RemoveRange(0, count);
            _origins.RemoveRange(0, count);
        }

        private void Report(WireFrame frame, int start, int length)
        {
            int end = start + length;
            var spans = new List<WireTextRange>();
            int first = _origins[start].Start, after = first;
            for (int i = start; i < end; i++)
            {
                var origin = _origins[i];
                _ignored -= origin.Characters;
                // Preserve gaps containing timestamps and interleaved diagnostic text.
                if (source.AsSpan(after, origin.Start - after).ContainsAnyExcept(" \t,，;；:：-"))
                {
                    spans.Add(new(first, after - first));
                    first = origin.Start;
                }
                after = origin.Start + origin.Characters;
            }
            spans.Add(new(first, after - first));
            if (frame.Valid) _valid++;
            else if (frame.Status == "校验失败") _checkFailed++;
            else if (frame.Status == "长度无效") _invalidLength++;
            else _incomplete++;
            emit(frame with { SourceRanges = spans.ToArray(), FirstLine = _origins[start].Line, LastLine = _origins[end - 1].Line });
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
