using System.Security.Cryptography;
using System.Text;

namespace FluentUartAssist.Core;

// Block hints are covered by the release signature. Each entry contains a 16-byte search
// prefix and a SHA-256 digest. A relocated block is usable only after a full hash match.
internal sealed record UpdateBlocks(int Length, int BlockSize, byte[] Index)
{
    private const int Prefix = 16, Entry = Prefix + 32;
    internal const int MaxBasis = 128 * 1024 * 1024;

    public static UpdateBlocks? Read(byte[] manifest, string name)
    {
        string header = "# blocks-v1 " + name + " ";
        var line = Encoding.UTF8.GetString(manifest).Split('\n').FirstOrDefault(s => s.StartsWith(header, StringComparison.Ordinal));
        if (line == null) return null;
        var fields = line[header.Length..].Split(' ');
        if (fields.Length != 3 || !int.TryParse(fields[0], out int length) || length is < 1 or > MaxBasis ||
            !int.TryParse(fields[1], out int size) || size is < 65536 or > 4194304) return null;
        int count = (length + size - 1) / size;
        if (count is < 2 or > 55) return null;
        byte[] index = new byte[count * Entry];
        return Convert.TryFromBase64String(fields[2], index, out int written) && written == index.Length
            ? new(length, size, index) : null;
    }

    internal readonly record struct Segment(int Target, int Source, int Count);

    internal List<Segment> Plan(byte[] basis, CancellationToken token)
    {
        List<Segment> plan = [];
        Span<byte> hash = stackalloc byte[32];
        for (int at = 0, i = 0; at < Length; at += BlockSize, i += Entry)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(Length - at, BlockSize);
            var key = Index.AsSpan(i, Prefix);
            int offset = count < Prefix ? -1 : basis.AsSpan().IndexOf(key);
            if (offset >= 0 && basis.Length - offset >= count)
            {
                SHA256.HashData(basis.AsSpan(offset, count), hash);
                if (!hash.SequenceEqual(Index.AsSpan(i + Prefix, 32))) offset = -1;
            }
            else offset = -1;
            if (plan.Count > 0 && offset < 0 && plan[^1].Source < 0)
                plan[^1] = plan[^1] with { Count = plan[^1].Count + count };
            else plan.Add(new(at, offset, count));
        }
        return plan;
    }
}
