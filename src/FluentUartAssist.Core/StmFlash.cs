namespace FluentUartAssist.Core;

public enum StmLayout { Unset, Page1K, Page2K, Page4K, Page8K, Page16K, Page32K, Page64K, Page128K, Mixed16, Mixed32, Page128B, Page256B }

public static class StmFlash
{
    public const int Start = 0x08000000, End = 0x09000000;
    public static readonly string[] LayoutNames = [
        "自动识别（ST-LINK / J-Flash）", "等大页 · 1 KiB", "等大页 · 2 KiB", "等大页 · 4 KiB",
        "等大页 · 8 KiB", "等大扇区 · 16 KiB", "等大扇区 · 32 KiB", "等大扇区 · 64 KiB",
        "等大扇区 · 128 KiB", "单 Bank · 4×16 + 64 + 7×128 KiB",
        "单 Bank · 4×32 + 128 + 7×256 KiB", "等大页 · 128 B", "等大页 · 256 B"
    ];

    public static FirmwareFile Load(string path, string address)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".bin" or ".hex"))
            throw new InvalidDataException("STM32 支持 .hex 和 .bin。");
        var file = FirmwareFile.Load(path, address, End);
        if (file.Blocks[0].Address < Start)
            throw new InvalidDataException("仅接受 0x08000000 起的 STM32 内部 Flash。");
        return file;
    }

    public static int[] Sectors(StmLayout layout, IEnumerable<FlashBlock> blocks)
    {
        int Index(int address)
        {
            int offset = address - Start;
            if (address < Start || address >= End) throw new InvalidDataException("地址超出 STM32 内部 Flash 窗口。");
            if (layout is StmLayout.Mixed16 or StmLayout.Mixed32)
            {
                int unit = layout == StmLayout.Mixed16 ? 16384 : 32768;
                if (offset < unit * 4) return offset / unit;
                if (offset < unit * 8) return 4;
                if (offset >= unit * 64) throw new InvalidDataException("地址超出单 Bank 布局。");
                return 4 + offset / (unit * 8);
            }
            int size = layout switch
            {
                >= StmLayout.Page1K and <= StmLayout.Page128K => 1024 << (layout - StmLayout.Page1K),
                StmLayout.Page128B => 128, StmLayout.Page256B => 256,
                _ => throw new InvalidDataException("请在设置 → 固件烧录中选择与芯片匹配的 Flash 布局，再执行擦除。")
            };
            return offset / size;
        }

        var sectors = new SortedSet<int>();
        foreach (var b in blocks)
        {
            int last = Index(b.End - 1);
            for (int n = Index(b.Address); n <= last; n++) sectors.Add(n);
        }
        return sectors.ToArray();
    }

    public static string Describe(int[] sectors)
    {
        var ranges = new List<string>();
        for (int i = 0; i < sectors.Length; i++)
        {
            int first = sectors[i];
            while (i + 1 < sectors.Length && sectors[i + 1] == sectors[i] + 1) i++;
            ranges.Add(first == sectors[i] ? $"{first}" : $"{first}–{sectors[i]}");
        }
        return string.Join("、", ranges);
    }
}
