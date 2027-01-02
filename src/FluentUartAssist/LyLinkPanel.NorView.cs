using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    FrameworkElement NorPage()
    {
        var source = Segments(["模拟", "实机"], norReal ? 1 : 0, NorSwitch);
        var header = V(10, Between(H(8, I("\uE950", 18, Blue), T("SPI Flash 编程器", 17, true),
            Badge("模式 0")), source),
            Between(V(4, T(NorReady ? norPart!.ToString() : "等待识别 · W25Q16 / 32 / 64 / 128", 15, true),
                    Wrap(norReal ? "CLK → CLK     DIO → DI     RX ← DO     TX → CS     ·     请先断开其他主机" : "模拟芯片为 2 MiB，前两个扇区预置测试数据。")),
                Allow(Btn("识别芯片", () => NorRun(NorAction.Identify), "\uE721", "blue"), NorIdle && (!norReal || online))),
            Rule(), Wrap(norNote, 13, Blue));
        if (NorRunning)
        {
            var bar = new ProgressBar { Maximum = Math.Max(1, norTotal), IsIndeterminate = norTotal == 0 };
            refresh.Add(() => bar.Value = Volatile.Read(ref norProgress));
            header.Children.Add(Between(Middle(bar), Anchor(Btn("停止", () => norStop?.Cancel(), "", "red"), 14)));
        }
        bool ready = NorReady && NorIdle;
        var rates = Select("SPI 时钟", NorRates.Select(k => $"{k} kHz").ToArray(), norRate,
            i => { if (NorIdle) { norRate = i; norState = ""; Render(); } }, 126);
        rates.IsEnabled = NorIdle;
        header.Children.Add(H(8, Small("时钟"), rates, Allow(Link("读状态", () => NorRun(NorAction.Status)), ready)));
        if (NorReady && norState.Length > 0) header.Children.Add(Mono(norState, 13, Blue));
        var range = V(12, Between(T("01    选择范围", 15, true), Allow(Link("修改范围", NorRange), ready)),
            Mono(NorBounds, 15, Blue), Small($"{norLength:N0} B    ·    读取、备份按 4 KiB 扇区对齐"),
            Box(V(4, Small("受影响的完整扇区"), Mono(NorAffected, 13, Gold),
                Small($"选区外保留 {NorEnd - NorFirst - norLength:N0} B")), Bg, 11),
            Left(H(8, Allow(Btn("读取扇区", () => NorRun(NorAction.Read), "\uE896", "blue"), ready),
                Allow(Btn("读全片", () =>
                {
                    if (!NorReady || !NorIdle) return;
                    norOffset = 0; norLength = norPart!.Capacity; norImage = null; norFile = "";
                    NorRun(NorAction.Read); Render();
                }), ready && norImage == null),
                Allow(Btn("保存备份", () => NorFile(true), "\uE74E"), ready && norData != null))),
            Rule(), Between(T("02    编程与校验", 15, true), Allow(Link("载入 BIN", () => NorFile(false)), ready)),
            Between(Wrap(norImage == null ? "尚未载入文件。擦除仅将选区填为 FF。" : $"{norFile}    ·    {norImage.Length:N0} B", 13),
                Allow(Btn("", () => { norImage = null; norFile = ""; Render(); }, "\uE711", "flat", "移除输入文件"), NorIdle && norImage != null)),
            Left(H(8, Allow(Btn("只校验", () => NorRun(NorAction.Verify)), ready && norImage != null),
                Allow(Btn("擦除选区", () => NorRun(NorAction.Erase), "", "red"), ready && NorBackedUp),
                Allow(Btn("写入并校验", () => NorRun(NorAction.Program), "", "blue"), ready && NorBackedUp && norImage != null))),
            Wrap(NorBackedUp ? "已覆盖所需扇区。操作前会再次核对备份和芯片内容。" :
                "擦写前请先按当前范围读取完整扇区。实机还需保存备份。每个扇区回读校验后才响应停止。", 13, Gold));
        if (!norReal && norImage == null)
            range.Children.Add(Left(Allow(Link("试用跨扇区写入示例", () =>
            {
                norImage = "FluentBench"u8.ToArray(); norOffset = 4092; norLength = norImage.Length; norFile = "示例.bin";
                NorRun(NorAction.Read);
            }), ready)));
        var preview = V(10, Between(T("读取快照", 16, true), Badge(norData == null ? "暂无数据" : $"{norData.Length:N0} B")));
        if (norData is { } data)
        {
            var hex = new StringBuilder("ADDRESS    00 01 02 03 04 05 06 07  08 09 0A 0B 0C 0D 0E 0F  ASCII\n");
            for (int i = norView; i < Math.Min(norView + 256, data.Length); i += 16)
            {
                hex.Append($"{norStart + i:X6}     ");
                for (int j = 0; j < 16; j++) hex.Append((j == 8 ? " " : "") + $"{data[i + j]:X2} ");
                hex.Append(' ');
                for (int j = 0; j < 16; j++) hex.Append(data[i + j] is >= 32 and < 127 ? (char)data[i + j] : '.');
                hex.AppendLine();
            }
            preview.Children.Add(H(5, Allow(Link("跳转地址", NorJump), NorIdle),
                Allow(Link("查看扇区差异", NorChanges), NorIdle && norStart == NorFirst && data.Length == NorEnd - NorFirst)));
            var text = Mono(hex.ToString().TrimEnd(), 13); text.IsTextSelectionEnabled = true;
            preview.Children.Add(Between(Mono($"0x{norStart:X6} — 0x{norStart + data.Length - 1:X6}"),
                H(6, Allow(Btn("", () => { norView -= 256; Render(); }, "\uE76B", "flat", "上一页"), norView >= 256),
                Small($"{norView / 256 + 1} / {data.Length / 256}"),
                Allow(Btn("", () => { norView += 256; Render(); }, "\uE76C", "flat", "下一页"), norView + 256 < data.Length))));
            preview.Children.Add(Box(new ScrollViewer { Content = text, HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto }, Bg, 12));
            var hash = Wrap("SHA-256   " + norHash, 12); hash.IsTextSelectionEnabled = true;
            preview.Children.Add(hash);
            if (norPath != "") preview.Children.Add(Wrap(norPath));
        }
        else preview.Children.Add(Box(V(10, T("备份原始内容", 15, true, Blue),
            Wrap("选择读取扇区或全片，在这里核对内容与 SHA-256。保存的全片 BIN 可以在「Flash 文件」中打开。"),
            Wrap("校验只读取选区。擦写会先合并扇区，跳过内容相同的扇区，完成后回读整扇区。")), Soft, 16));
        return V(12, Panel(header), narrow ? V(12, Panel(range), Panel(preview)) :
            Cols((1, Panel(range)), (1.27, Anchor(Panel(preview), 12))));
    }
}
