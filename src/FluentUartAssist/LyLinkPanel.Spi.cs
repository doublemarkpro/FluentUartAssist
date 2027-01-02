using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private string spiTx = "9F", spiKhz = "1000", spiPad = "3", spiDummy = "FF", spiName = "读 JEDEC ID";
    private int spiMode;
    private bool spiNoCs;
    private readonly List<LyLinkSpiTemplate> spiFavorites = [];

    private LyLinkSpiTemplate SpiDraft() => new(spiName, spiTx, spiMode, BusInteger(spiKhz, 50, 4000, "SPI 时钟 / kHz"),
        spiNoCs, BusInteger(spiPad, 0, LyLinkClient.SpiMaxBytes - 1, "填充长度"), spiDummy);
    private LyLinkBusRequest SpiCommand() => LyLinkBusRequest.Spi(spiTx, spiMode, BusInteger(spiKhz, 50, 4000, "SPI 时钟 / kHz"),
        spiNoCs, BusInteger(spiPad, 0, LyLinkClient.SpiMaxBytes - 1, "填充长度"), spiDummy);

    private void UseSpiTemplate(LyLinkSpiTemplate item)
    {
        if (!BusIdle) return;
        spiTx = item.Tx;
        spiKhz = item.Khz.ToString();
        spiMode = item.Mode;
        spiNoCs = item.NoCs;
        spiDummy = item.Dummy;
        spiPad = item.Padding.ToString();
        spiName = item.Name;
        error = "";
        spiState.Note = $"已载入「{item.Name}」，尚未发送。";
        Render();
    }

    private async void ImportSpi()
    {
        string? path = await BusPick(".json", "SPI 模板");
        if (path == null || !BusIdle) return;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 1 or > 16384) throw new InvalidDataException("请选择不超过 16 KiB 的 SPI 模板。");
            using var reader = new StreamReader(file);
            var template = LyLinkSpiTemplate.FromJson(reader.ReadToEnd());
            UseSpiTemplate(template);
        }
        catch (Exception ex) { Warn("载入 SPI 模板失败 · " + ex.Message); }
    }

    private async void SaveSpiTemplate(bool file)
    {
        if (!BusIdle) return;
        LyLinkSpiTemplate item;
        try
        {
            item = SpiDraft();
            item.Request();
        }
        catch (ArgumentException ex) { Warn(ex.Message); return; }
        if (file)
        {
            await BusSave(spiState, ".json", "SPI 模板", item.ToJson);
            return;
        }
        int index = spiFavorites.FindIndex(t => t.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            if (!await Dialog("替换会话模板", Wrap("将用当前配置替换「" + item.Name + "」。"), "替换")) return;
            spiFavorites[index] = item;
        }
        else
        {
            if (spiFavorites.Count >= 20) { Warn("会话最多收藏 20 个模板，请先删除不需要的模板。"); return; }
            spiFavorites.Add(item);
        }
        error = "";
        spiState.Note = "已收藏到当前会话。导出 JSON 可在其他会话复用。";
        StateChanged?.Invoke();
        Render();
    }

    private async void RemoveSpiTemplate(LyLinkSpiTemplate item)
    {
        if (!BusIdle || !await Dialog("移除收藏", Wrap("仅移除会话中的「" + item.Name + "」，磁盘上的模板保持不变。"), "移除")) return;
        spiFavorites.Remove(item);
        spiState.Note = "";
        StateChanged?.Invoke();
        Render();
    }

    private FrameworkElement SpiPage()
    {
        var preview = Wrap("", 12);
        void Preview()
        {
            try
            {
                var command = SpiCommand();
                preview.Text = $"总长 {command.Receive:N0} B  ·  {command.Receive * 8:N0} 个时钟周期  ·  " +
                    $"理论时长 {command.Receive * 8000d / command.Clock:0.##} µs";
                preview.Foreground = B(Muted);
            }
            catch (ArgumentException ex) { preview.Text = ex.Message; preview.Foreground = B(Red); }
        }
        var mode = Fill(Select("SPI 模式", ["0  ·  0 / 0", "1  ·  0 / 1", "2  ·  1 / 0", "3  ·  1 / 1"], spiMode, i =>
        {
            spiMode = i;
            Preview();
        }));
        mode.IsEnabled = BusIdle;
        var khz = BusInput("SPI 时钟", spiKhz, s => { spiKhz = s; Preview(); }, 4);
        var cs = Fill(Select("SPI 片选", ["自动片选", "外部片选"], spiNoCs ? 1 : 0, i => { spiNoCs = i == 1; Preview(); }));
        cs.IsEnabled = BusIdle;
        var tx = BusInput("SPI 发送 HEX", spiTx, s => { spiTx = s; Preview(); }, 2048, true);
        tx.PlaceholderText = "例如 9F";
        var pad = BusInput("SPI 填充字节数", spiPad, s => { spiPad = s; Preview(); }, 3);
        var dummy = BusInput("填充 HEX", spiDummy, s => { spiDummy = s; Preview(); }, 4);
        var send = Allow(Btn("收发一次", () => RunBus(spiState, SpiCommand), "\uE724", "blue"), BusAllowed(spiState));
        tx.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || !send.IsEnabled ||
                !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
            args.Handled = true;
            RunBus(spiState, SpiCommand);
        };
        Preview();
        var main = Panel(V(9, Between(T("传输参数", 15, true), Small("MSB 优先   ·   50–4000 kHz")),
            BusFields((1.27, BusField("模式 · CPOL / CPHA", mode)), (.86, BusField("时钟 / kHz", khz)), (1, BusField("片选", cs))),
            BusField("发送数据 / HEX   ·   Ctrl + Enter 收发一次", tx),
            BusFields((1, BusField("追加填充 / B", pad)), (1, BusField("填充值 / HEX", dummy)), (-1, Anchor(send, 0, 19))),
            preview, Wrap("一次发送一个完整帧，含填充最多 505 B。RX 与 TX 逐字节对应，返回值保留指令阶段的字节。", 12)), 13);

        var name = BusInput("SPI 模板名称", spiName, value => spiName = value, 48);
        var template = Fill(Select("内置指令", LyLinkSpiTemplate.Presets.Select(item => item.Name).ToArray(),
            -1, i => UseSpiTemplate(LyLinkSpiTemplate.Presets[i])));
        template.PlaceholderText = "选择内置示例…";
        template.IsEnabled = BusIdle;
        var actions = H(5, Allow(Btn("收藏", () => SaveSpiTemplate(false)), BusIdle),
            Allow(Btn("导入", ImportSpi), BusIdle), Allow(Btn("导出", () => SaveSpiTemplate(true)), BusIdle));
        var library = V(9, T("指令模板", 15, true), template, BusField("模板名称", name), actions,
            Wrap("内置 Flash 指令仅作示例。载入后先核对模式、片选、命令和填充字节。", 12), Rule(), Small("当前会话收藏"));
        if (spiFavorites.Count == 0) library.Children.Add(Wrap("收藏常用命令，或导出 JSON 留存。", 12));
        else
        {
            var list = V(4);
            foreach (var saved in spiFavorites)
            {
                var use = Allow(Btn("", () => UseSpiTemplate(saved), "", "flat", "载入 " + saved.Name), BusIdle);
                use.Content = T(saved.Name, 13, true, Blue);
                use.HorizontalAlignment = HorizontalAlignment.Stretch;
                use.HorizontalContentAlignment = HorizontalAlignment.Left;
                list.Children.Add(Between(use, Allow(Btn("", () => RemoveSpiTemplate(saved), "\uE74D", "flat", "移除收藏"), BusIdle)));
            }
            library.Children.Add(new ScrollViewer { Content = list, MaxHeight = 140 });
        }
        var side = Panel(library, 13);
        var layout = V(10, BusHeader(spiState), tight ? V(10, main, side) : BusFields((1.58, main), (1, side)), BusResult(spiState));
        if (!BusRunning) { layout.Children.Add(BusPlanPanel(spiState)); layout.Children.Add(BusHistory(spiState)); }
        return layout;
    }
}
