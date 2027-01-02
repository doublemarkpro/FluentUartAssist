namespace FluentUartAssist.Core;

public static class LyLinkNorDelta
{
    public static (int Address, int Count)[] Compare(byte[] original, int start, int address, int length, byte[]? file)
    {
        if (start < 0 || start % 4096 != 0 || original.Length % 4096 != 0 ||
            original.Length > int.MaxValue - start || address < start || length < 1 ||
            length > start + original.Length - address || file != null && file.Length != length)
            throw new InvalidDataException("完整扇区备份与当前选区不匹配。");
        var output = new List<(int, int)>();
        for (int p = 0; p < original.Length; p += 4096)
        {
            int first = -1, count = 0;
            for (int i = Math.Max(address, start + p); i < Math.Min(address + length, start + p + 4096); i++)
            {
                if (original[i - start] == (file == null ? 255 : file[i - address])) continue;
                if (first < 0) first = i;
                count++;
            }
            if (first >= 0) output.Add((first, count));
        }
        return output.ToArray();
    }
}
