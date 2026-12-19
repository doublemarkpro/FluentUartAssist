using System.Text;

namespace FluentUartAssist.Core;

public static class MspImage
{
    public const int Limit = 1 << 20;
    public const string BootBase = "0xC000";
    public const string AppBase = "0x20000";

    public static FlashBlock[] Merge(IEnumerable<FlashBlock> source)
    {
        var result = new List<FlashBlock>();
        foreach (var b in source.OrderBy(b => b.Address))
        {
            if (b.Address < 0 || b.Data.Length == 0 || b.Address > Limit - b.Data.Length)
                throw new InvalidDataException("MSP430 映像超出 20 位地址空间。");
            if (result.Count == 0 || result[^1].End <= b.Address) { result.Add(b); continue; }
            var previous = result[^1];
            int shared = Math.Min(previous.End - b.Address, b.Data.Length);
            for (int i = 0; i < shared; i++)
                if (previous.Data[b.Address - previous.Address + i] != b.Data[i])
                    throw new InvalidDataException($"BOOT 和 APP 在 0x{b.Address + i:X5} 的内容冲突。");
            if (b.End > previous.End) result[^1] = new(previous.Address, [.. previous.Data, .. b.Data[shared..]]);
        }
        return FirmwareFile.Validate(result, Limit);
    }

    public static string ToHex(IEnumerable<FlashBlock> image, int limit = Limit)
    {
        var text = new StringBuilder();
        void Row(int type, int address, ReadOnlySpan<byte> data)
        {
            int sum = data.Length + (address >> 8) + (address & 255) + type;
            foreach (var b in data) sum += b;
            text.Append($":{data.Length:X2}{address:X4}{type:X2}{Convert.ToHexString(data)}{(-sum & 255):X2}\r\n");
        }
        int upper = -1;
        foreach (var b in limit == Limit ? Merge(image) : FirmwareFile.Validate(image, limit))
            for (int a = b.Address; a < b.End;)
            {
                int low = a & 65535;
                if (upper != a >> 16) { upper = a >> 16; Row(4, 0, [(byte)(upper >> 8), (byte)upper]); }
                int size = Math.Min(16, Math.Min(b.End - a, 65536 - low));
                Row(0, low, b.Data.AsSpan(a - b.Address, size));
                a += size;
            }
        Row(1, 0, []);
        return text.ToString();
    }
}
