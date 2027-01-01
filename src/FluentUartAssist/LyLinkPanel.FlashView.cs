using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private string FlashUnit => flashChip == LyLinkFlashChip.STM32F103RC ? "页" : "扇区";
    private static string FlashSize(int size) => size >= 1024 && size % 1024 == 0 ? $"{size / 1024:N0} KiB" : $"{size:N0} B";

    private FrameworkElement FlashPage()
    {
        bool idle = !busy && !Tracing && !FlashRunning;
        var mode = Segments(["模拟", "实机"], flashReal ? 1 : 0, i => SelectFlashMode(i == 1));
        mode.IsHitTestVisible = idle;
        mode.Opacity = idle ? 1 : .75;
        var title = H(12, Sized(Box(Center(I("\uE950", 23, Blue)), Soft, 0), 48, 48),
            V(4, H(9, T("在线烧录", 18, true),
                flashReal ? Badge("目标 MCU", Red, dark ? "45272B" : "FFF2F2", true)
                          : Badge("模拟环境", Gold, dark ? "493C24" : "FFF2D6", true)),
                Small(flashReal ? $"CMSIS-DAP v2  ·  {speed / 1000} kHz  ·  {mcu?.Model ?? "目标未识别"}"
                    : "在电脑内存中模拟，不访问目标板")));
        var actions = H(9, mode, Anchor(VRule(), 5, 2, 5, 2));
        if (!flashReal) actions.Children.Add(Allow(Btn("运行示例", FlashExample, "\uE768", "link"), idle));
        actions.Children.Add(Allow(Btn("导入固件", ImportFlash, "\uE8E5"), idle));
        var chip = Select("目标型号", ["STM32F103RC  ·  256 KiB", "STM32F407VE  ·  512 KiB"],
            (int)flashChip, ChangeFlashChip, 224);
        chip.IsEnabled = idle;
        var file = flashImage;
        var fileName = T(file == null ? "请选择 BIN、HEX 或 ELF / AXF" : flashExample ? "内置示例  ·  Demo.bin" : file.Name,
            14, file != null, file == null ? Muted : Ink);
        if (file != null) ToolTipService.SetToolTip(fileName, file.Name + "\nSHA-256  " + file.Digest);
        var address = flashExample || (file != null && !IsBin) ?
            (FrameworkElement)Mono(file == null ? "—" : $"0x{file.Blocks[0].Address:X8}", 14, Ink) :
            Allow(Btn(binBase, SetFlashBase, "\uE70F", "", "设置 BIN 基址"), idle);
        var settings = Cols((-1, V(5, Small("目标型号"), chip)), (-1, Anchor(VRule(), 18, 0, 18)),
            (1, V(5, Small("固件文件"), Sized(fileName, double.NaN, 33))), (-1, Anchor(VRule(), 18, 0, 18)),
            (-1, V(5, Small(IsBin || file == null ? "BIN 基址" : "首段地址"), Sized(address, 153, 33))));
        var head = Panel(V(14, tight ? V(9, title, Left(actions)) : Between(title, actions), Rule(), settings));
        var middle = flashPlan is { } plan ? FlashLayout(plan) : FlashEmpty();
        return V(12, head, middle, FlashOperation());
    }

    private FrameworkElement FlashEmpty()
    {
        bool bad = flashIssue.Length != 0;
        var note = bad ? flashIssue : "导入文件后可查看镜像地址、实际擦除范围和需要保留的数据。";
        var empty = V(10, Center(I(bad ? "\uE7BA" : "\uE7C3", 31, bad ? Red : Blue)),
            Center(T(bad ? "镜像与所选型号不匹配" : "等待载入固件", 17, true)), Center(Wrap(note, 14, bad ? Red : Muted)),
            Center(Allow(Btn("选择固件文件", ImportFlash, "\uE8E5", "blue"), !busy && !Tracing)));
        return Panel(Center(empty), 26);
    }

    private FrameworkElement FlashLayout(LyLinkFlashPlan plan)
    {
        var row = Between(H(9, T("Flash 布局", 16, true), Badge($"{plan.Image.Blocks.Length} 个数据段")),
            Allow(Btn("地址详情", ShowFlashRanges, "\uE8A5", "link"), !FlashRunning));
        var block = plan.Image.Blocks;
        var address = $"0x{block[0].Address:X8} – 0x{block[^1].End - 1:X8}";
        var metrics = Cols((1.52, V(4, Small("镜像地址跨度"), Mono(address, tight ? 13 : 15, Ink))),
            (1, V(4, Small("镜像数据"), T(FlashSize(plan.DataBytes), 16, true, Blue))),
            (1.22, V(4, Small($"擦除范围 · {plan.Sectors.Length} {FlashUnit}"), T(FlashSize(plan.EraseBytes), 16, true))),
            (1, V(4, Small("同区保留"), T(FlashSize(plan.EraseBytes - plan.DataBytes), 16, true, Gold))));
        var legend = H(15, H(6, Dot(Blue), Small("镜像数据")), H(6, Dot(Gold), Small("保留并写回")), H(6, Dot(Line), Small("未涉及")));
        var caption = Between(legend, Small($"SHA-256  {plan.Image.Digest[..16]}…"));
        return Panel(V(12, row, metrics, FlashMap(plan), caption));
    }

    private FrameworkElement FlashMap(LyLinkFlashPlan plan)
    {
        const int origin = LyLinkFlashImage.FlashBase;
        var map = new Grid { Height = 24, Background = B(Line), CornerRadius = new(4) };
        var paint = new Microsoft.UI.Xaml.Shapes.Path { Fill = B(Blue) };
        var preserve = new Microsoft.UI.Xaml.Shapes.Path { Fill = B(Gold) };
        map.Children.Add(preserve);
        map.Children.Add(paint);
        // Scale actual address spans to the whole device. Coalesce sub-pixel gaps for display only.
        Microsoft.UI.Xaml.Media.GeometryGroup Bands(IEnumerable<(int address, int end)> ranges, double width)
        {
            var geometry = new Microsoft.UI.Xaml.Media.GeometryGroup();
            double x = -1, right = -1;
            void Flush()
            {
                if (x < 0) return;
                geometry.Children.Add(new Microsoft.UI.Xaml.Media.RectangleGeometry
                { Rect = new Windows.Foundation.Rect(x, 0, Math.Max(1, right - x), 24) });
            }
            foreach (var (address, end) in ranges)
            {
                double l = Math.Floor((address - origin) * width / plan.Capacity);
                if (l > right) { Flush(); x = l; }
                right = Math.Ceiling((end - origin) * width / plan.Capacity);
            }
            Flush();
            return geometry;
        }
        map.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0) return;
            preserve.Data = Bands(plan.Sectors.Select(s => (s.Address, s.End)), e.NewSize.Width);
            paint.Data = Bands(plan.Image.Blocks.Select(b => (b.Address, b.End)), e.NewSize.Width);
        };
        var ticks = new Grid();
        int count = plan.Chip == LyLinkFlashChip.STM32F103RC ? 16 : 32;
        for (int i = 0; i < count; i++)
        {
            ticks.ColumnDefinitions.Add(new ColumnDefinition());
            bool boundary = plan.Chip == LyLinkFlashChip.STM32F103RC || i is 1 or 2 or 3 or 4 or 8 or 16 or 24;
            if (i > 0 && boundary) Add(ticks, new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 1, Background = B(Card) }, i);
        }
        map.Children.Add(ticks);
        AutomationProperties.SetName(map, $"镜像 {plan.DataBytes} 字节，整区擦除 {plan.EraseBytes} 字节。");
        return V(5, map, Between(Mono("0x08000000", 12, Muted), Mono($"0x{origin + plan.Capacity - 1:X8}", 12, Muted)));
    }

    private FrameworkElement FlashOperation()
    {
        string block = FlashBlocker();
        bool enabled = !busy && !Tracing && flashPlan != null && block.Length == 0;
        var commands = H(8);
        if (FlashRunning)
        {
            var stop = Btn(flashStop!.IsCancellationRequested ? "正在停止…" : "取消任务",
                () => { flashStop?.Cancel(); Render(); }, "\uE71A", "red");
            commands.Children.Add(Allow(stop, !flashStop.IsCancellationRequested));
        }
        else
        {
            commands.Children.Add(Allow(Btn("只校验", () => StartFlash(true), "\uE73E"), enabled));
            commands.Children.Add(Allow(Btn(flashReal ? "开始烧录" : "模拟烧录", () => StartFlash(false), "\uE768",
                flashReal ? "red" : "blue"), enabled));
        }
        var percent = T("0%", 18, true, Blue);
        var title = Between(H(12, T(flashVerify ? "校验进度" : "烧录进度", 16, true), percent), commands);
        var progress = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, Foreground = B(Blue) };
        AutomationProperties.SetName(progress, "总进度");
        var phases = new[] { "读取原数据", "擦除", "写入", "回读校验" };
        var labels = phases.Select(s => T(s, 13, true, Muted)).ToArray();
        var icons = phases.Select(_ => I("\uEA3A", 15, Muted)).ToArray();
        var steps = Cols(Enumerable.Range(0, 4).Select(i => (1d, (FrameworkElement)H(7, icons[i], labels[i]))).ToArray());
        var line = Wrap("", 13);
        var offset = Mono("", 13, Muted);
        var details = Between(line, offset);
        var area = V(13, title, flashVerify ? new Grid { Height = 0 } : steps, progress, details);
        if (!FlashRunning && block.Length > 0)
            area.Children.Add(Between(Wrap(block, 13, Gold), flashReal ?
                Link("前往调试接口", () => { page = 5; Render(); }) : Link("前往变量追踪", () => { page = 6; Render(); })));
        refresh.Add(() =>
        {
            var p = Volatile.Read(ref flashUpdate);
            int amount = p?.Percent ?? 0;
            percent.Text = $"{amount}%";
            progress.Value = amount;
            bool success = !flashFailed && p?.Phase == LyLinkFlashPhase.Complete;
            var tone = flashFailed ? Red : success ? Green : Blue;
            percent.Foreground = progress.Foreground = B(tone);
            int phase = p == null ? -1 : (int)p.Phase;
            for (int i = 0; i < labels.Length; i++)
            {
                var color = i < phase ? Green : i == phase ? tone : Muted;
                icons[i].Glyph = i < phase ? "\uE73E" : i == phase ? "\uE768" : "\uEA3A";
                labels[i].Foreground = icons[i].Foreground = B(color);
            }
            line.Text = flashResult.Length > 0 ? flashResult :
                FlashRunning ? flashStop?.IsCancellationRequested == true ? "等待当前区域写回和校验结束，请勿断电…" : p?.Message ?? "正在核对目标…" :
                flashReal ? "实机会停核并逐区擦写，请先备份数据，烧录后手动复位。" : "支持只校验。模拟烧录完成后，可再次比对当前模拟 Flash。";
            line.Foreground = B(flashFailed ? Red : success ? Green : Muted);
            offset.Text = p != null && !success ? $"    {FlashUnit} {p.Sector}  ·  0x{p.Address:X8}" : "";
        });
        return Panel(area);
    }
}
