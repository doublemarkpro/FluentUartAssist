using System.Text;

namespace FluentUartAssist.Core;

public enum WireFormat { Text, Hex }
public enum LineEnding { None, CrLf, Lf, Cr }

public sealed record Packet(byte[] Bytes, string Suffix, string? Error)
{
    public const int MaxLength = 64 * 1024;


    public static Packet Create(string input, WireFormat format, LineEnding ending, Charset charset = Charset.Utf8, bool escapes = false)
    {
        byte[] payload;
        if (format == WireFormat.Text)
        {
            try
            {
                var encoding = charset.EncodingFor(true);
                payload = escapes ? EscapedText.Encode(input, encoding) : encoding.GetBytes(input);
            }
            catch (FormatException ex) { return Invalid(ex.Message); }
            catch (EncoderFallbackException) { return Invalid("当前编码无法表示输入的字符"); }
        }
        else
        {
            var buffer = new List<byte>(Math.Min(input.Length / 2, MaxLength));
            int high = -1, highAt = 0;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (char.IsWhiteSpace(c)) continue;
                int digit = c switch
                {
                    >= '0' and <= '9' => c - '0',
                    >= 'a' and <= 'f' => c - 'a' + 10,
                    >= 'A' and <= 'F' => c - 'A' + 10,
                    _ => -1
                };
                if (digit < 0) return Invalid($"第 {i + 1} 个字符不是十六进制数字");
                if (high < 0)
                {
                    high = digit;
                    highAt = i;
                    continue;
                }
                buffer.Add((byte)((high << 4) | digit));
                high = -1;
                if (buffer.Count > MaxLength) return Invalid("单次最多发送 64 KiB");
            }
            if (high >= 0) return Invalid($"第 {highAt + 1} 个字符缺少配对数字");
            payload = buffer.ToArray();
        }

        byte[] suffix = ending switch
        {
            LineEnding.CrLf => [13, 10],
            LineEnding.Lf => [10],
            LineEnding.Cr => [13],
            _ => []
        };
        if (payload.Length + suffix.Length > MaxLength) return Invalid("单次最多发送 64 KiB（含附加字节）");
        if (payload.Length == 0) return new([], "", null);
        return new([.. payload, .. suffix], FormatHex(suffix), null);
    }

    private static Packet Invalid(string error) => new([], "", error);

    public static string FormatHex(byte[] bytes) =>
        bytes.Length == 0 ? "" : string.Create(bytes.Length * 3 - 1, bytes, static (chars, data) =>
        {
            const string hex = "0123456789ABCDEF";
            int j = 0;
            for (int i = 0; i < data.Length; i++)
            {
                if (i != 0) chars[j++] = ' ';
                chars[j++] = hex[data[i] >> 4];
                chars[j++] = hex[data[i] & 15];
            }
        });
}
