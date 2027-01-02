using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkFatHit(LyLinkFatEntry Entry, LyLinkFatEntry[] Folders)
{
    public string Path => string.Join("/", Folders.Skip(1).Select(f => f.Name).Append(Entry.Name));
}

/// <summary>Plain filename hints near a possible LittleFS volume. Never mount or infer file boundaries.</summary>
public sealed record LyLinkNameHint(int Address, string Text, string Hex)
{
    public static LyLinkNameHint[] Find(byte[] data, int offset = 0)
    {
        if (offset < 0 || offset >= data.Length || data.Length > LyLinkFatImage.MaxBytes)
            throw new InvalidDataException("请核对文件大小和卷起点。");
        if (data.AsSpan(offset).IndexOf("littlefs"u8) < 0) return [];
        List<LyLinkNameHint> result = [];
        int first = offset;
        for (int i = offset; i <= data.Length && result.Count < 64; i++)
        {
            if (i < data.Length && data[i] is >= 33 and < 127) continue;
            if (i - first is >= 3 and <= 100)
            {
                var part = data.AsSpan(first, i - first);
                int dot = part.LastIndexOf((byte)'.');
                if (dot > 0 && part.Length - dot is >= 2 and <= 9 &&
                    part[(dot + 1)..].ToArray().All(b => char.IsAsciiLetterOrDigit((char)b)))
                {
                    int begin = Math.Max(offset, first - 8);
                    result.Add(new(first, Encoding.ASCII.GetString(part),
                        Convert.ToHexString(data.AsSpan(begin, Math.Min(data.Length, i + 8) - begin))));
                }
            }
            first = i + 1;
        }
        return result.ToArray();
    }
}

public sealed partial class LyLinkFatImage
{
    public IEnumerable<LyLinkFatHit> Find(string name)
    {
        return Walk([Root]);
        IEnumerable<LyLinkFatHit> Walk(LyLinkFatEntry[] trail)
        {
            foreach (var item in trail[^1].Children)
            {
                if (item.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) yield return new(item, trail);
                if (item.IsDirectory)
                    foreach (var hit in Walk([.. trail, item])) yield return hit;
            }
        }
    }
}
