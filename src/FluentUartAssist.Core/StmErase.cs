using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public static class StmErase
{
    // Only unambiguous single-bank parts. Never infer a dual-bank mode from a family name.
    public static StmDevice Project(string part, StmLayout layout)
    {
        var m = Regex.Match(part, @"^STM32F(10[123]|40[57]|41[57])[A-Z]([468BCEG])(?:[A-Z][0-9])?$", RegexOptions.IgnoreCase);
        int kib = m.Groups[2].Value.ToUpperInvariant() switch
        { "4" => 16, "6" => 32, "8" => 64, "B" => 128, "C" => 256, "E" => 512, "G" => 1024, _ => 0 };
        bool f1 = m.Groups[1].Value.StartsWith("10");
        if (m.Success && (f1 ? kib <= 512 : kib >= 512))
        {
            var expected = f1 ? kib <= 128 ? StmLayout.Page1K : StmLayout.Page2K : StmLayout.Mixed16;
            if (layout != StmLayout.Unset && layout != expected)
                throw new InvalidDataException($"手动布局与 {part} 工程不符，请切换为自动识别并核对芯片。");
            layout = expected;
        }
        else if (layout == StmLayout.Unset)
            throw new InvalidDataException($"无法从 {part} 确认扇区，请配置已核对的布局或使用 ST-LINK 自动识别。");
        int end = StmFlash.Start + 1024 * (kib > 0 ? kib : layout switch
        { StmLayout.Mixed16 => 1024, StmLayout.Mixed32 => 2048, _ => 16384 });
        var pages = new List<StmPage>();
        for (int a = StmFlash.Start; a < end;)
        {
            int i = pages.Count;
            int size = layout switch
            {
                StmLayout.Mixed16 or StmLayout.Mixed32 when i < 12 =>
                    (i < 4 ? 1 : i == 4 ? 4 : 8) * (layout == StmLayout.Mixed16 ? 16384 : 32768),
                >= StmLayout.Page1K and <= StmLayout.Page128K => 1024 << (layout - StmLayout.Page1K),
                StmLayout.Page128B => 128,
                StmLayout.Page256B => 256,
                _ => throw new InvalidDataException("无法确认 J-Link 扇区布局。")
            };
            if (size > end - a) throw new InvalidDataException("扇区布局与容量不匹配。");
            pages.Add(new(i, a, size));
            a += size;
        }
        return new(part, 0, "", pages.ToArray());
    }

    public static StmPage[] Select(FlashOptions o, StmDevice device, FlashBlock[] image)
    {
        var used = device.Sectors(image).ToHashSet();
        var pages = device.Pages.Where(p => used.Contains(p.Index)).ToArray();
        if (pages.Length == 0) throw new InvalidDataException("没有需要擦除的扇区。");
        if (o.Slots == 0 && image[0].Address != pages[0].Start)
            throw new InvalidDataException($"APP 起始地址与扇区 {pages[0].Index} 的起点不一致，可能影响 BOOT，已阻止擦除。");
        if (o.Slots is 0 or 1)
        {
            string other = o.Slots == 0 ? o.Boot : o.File;
            if (other.Length != 0)
            {
                var keep = StmFlash.Load(other, o.Slots == 0 ? o.BootAddress : o.Address);
                if (device.Sectors(keep.Blocks).Any(used.Contains))
                    throw new InvalidDataException("BOOT 和 APP 共用扇区，已阻止单区擦除。请核对两份固件及分区。");
            }
        }
        return pages;
    }
}
