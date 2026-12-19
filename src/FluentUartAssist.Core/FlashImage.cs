using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FluentUartAssist.Core;

// MSP430 and STM32 addresses are bytes. C28x files use separate, word-based validation.
public sealed record FlashBlock(int Address, byte[] Data)
{
    public int End => checked(Address + Data.Length);
    public override string ToString() => $"0x{Address:X} – 0x{End - 1:X}  ·  {Data.Length:N0} B";
}

public sealed record FirmwareFile(string Path, string Digest, FlashBlock[] Blocks)
{
    public static FirmwareFile Load(string path, string binAddress, int limit)
    {
        byte[] bytes = ReadLimited(path);
        var blocks = System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".hex" or ".ihex" or ".a43" => ParseHex(bytes, limit),
            ".bin" => Validate([new(ParseAddress(binAddress), bytes)], limit),
            _ => throw new InvalidDataException("请选择 Intel HEX 或带有基址的 BIN 文件。")
        };
        return new(path, Convert.ToHexString(SHA256.HashData(bytes)), blocks);
    }

    public static byte[] ReadLimited(string path, int max = 32 * 1024 * 1024)
    {
        if (!System.IO.Path.IsPathFullyQualified(path)) throw new InvalidDataException("请选择本地文件的完整路径。");
        using var f = File.OpenRead(path);
        if (f.Length is 0 || f.Length > max) throw new InvalidDataException($"文件为空或大于 {max / 1048576} MiB。");
        byte[] data = new byte[f.Length];
        f.ReadExactly(data);
        return data;
    }

    public static int ParseAddress(string text)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (!int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int n) || n < 0)
            throw new InvalidDataException("BIN 文件必须指定十六进制基址。");
        return n;
    }

    public static FlashBlock[] Validate(IEnumerable<FlashBlock> source, int limit)
    {
        var sorted = source.OrderBy(b => b.Address).ToArray();
        if (sorted.Length == 0) throw new InvalidDataException("固件没有可写数据。");
        int end = 0;
        foreach (var b in sorted)
        {
            if (b.Address < 0 || b.Data.Length == 0 || b.Address > limit - b.Data.Length)
                throw new InvalidDataException($"固件地址越界 0x{b.Address:X}。");
            if (b.Address < end) throw new InvalidDataException($"固件在 0x{b.Address:X} 重叠。");
            end = b.End;
        }
        return sorted;
    }

    public static FlashBlock[] ParseHex(byte[] contents, int limit)
    {
        using var reader = new StreamReader(new MemoryStream(contents), Encoding.ASCII, true);
        var parts = new List<FlashBlock>();
        long origin = 0;
        int lineNumber = 0;
        bool done = false;
        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0) continue;
            InvalidDataException Bad() => new($"Intel HEX 第 {lineNumber} 行格式、地址或校验和错误。");
            if (done || line.Length is < 11 or > 521 || line[0] != ':' || parts.Count > 1_000_000) throw Bad();
            byte[] row;
            try { row = Convert.FromHexString(line.AsSpan(1)); }
            catch (FormatException) { throw Bad(); }
            int size = row[0], address = row[1] * 256 + row[2];
            if (row.Length != size + 5 || (row.Sum(b => (int)b) & 255) != 0) throw Bad();
            switch (row[3])
            {
                case 0 when size > 0 && address + size <= 65536 && origin + address + size <= limit:
                    parts.Add(new((int)origin + address, row[4..^1]));
                    break;
                case 1 when size == 0 && address == 0: done = true; break;
                case 2 or 4 when size == 2 && address == 0:
                    origin = (long)(row[4] * 256 + row[5]) << (row[3] == 2 ? 4 : 16);
                    break;
                case 3 or 5 when size == 4 && address == 0: break;
                default: throw Bad();
            }
        }
        if (!done) throw new InvalidDataException("Intel HEX 缺少结束记录。");
        var sorted = Validate(parts, limit);
        var runs = new List<FlashBlock>();
        for (int i = 0; i < sorted.Length;)
        {
            int start = sorted[i].Address, end = i + 1;
            while (end < sorted.Length && sorted[end - 1].End == sorted[end].Address) end++;
            var data = new byte[sorted[end - 1].End - start];
            for (; i < end; i++) sorted[i].Data.CopyTo(data, sorted[i].Address - start);
            runs.Add(new(start, data));
        }
        return runs.ToArray();
    }
}
