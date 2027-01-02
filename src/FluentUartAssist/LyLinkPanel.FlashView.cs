using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private string FlashUnit => flashChip == LyLinkFlashChip.STM32F103RC ? "页" : "扇区";
    private static string FlashSize(int size) => size >= 1024 && size % 1024 == 0 ? $"{size / 1024:N0} KiB" : $"{size:N0} B";
    private bool FlashEditable => !busy && !Tracing && !FlashRunning;
    private string FlashColor(int index) => (index % 5) switch
    {
        0 => Blue, 1 => dark ? "54D6BD" : "008678", 2 => dark ? "B49AFF" : "7754B8",
        3 => dark ? "FF9DCD" : "BF4982", _ => dark ? "8ED9F4" : "1585A6"
    };
    private string KeepColor => dark ? "DCA355" : "E5AD59";

    private FrameworkElement FlashPage()
    {
        var mode = Segments(["模拟", "实机"], flashReal ? 1 : 0, i => SelectFlashMode(i == 1));
        mode.IsHitTestVisible = FlashEditable;
        mode.Opacity = FlashEditable ? 1 : .65;
        var chip = Select("目标型号", ["STM32F103RC  ·  256 KiB", "STM32F407VE  ·  512 KiB"],
            (int)flashChip, ChangeFlashChip, 214);
        chip.IsEnabled = FlashEditable;
        var title = Cols((-1, Anchor(Sized(Box(Center(I("\uE950", 21, Blue)), Soft), 42, 42), 0, 0, 11)),
            (1, V(2, H(9, T("在线烧录", 17, true),
                flashReal ? Badge("实机", Red, dark ? "45272B" : "FFF0F0", true) : Badge("模拟环境", Blue, Soft, true)),
                Small(flashReal ? $"SWD  ·  {speed / 1000} kHz  ·  {mcu?.Model ?? "目标未识别"}" : "仅访问模拟内存，不会写入目标板"))));
        var settings = H(10, chip, mode);
        var sections = V(11, Panel(tight ? V(9, title, Left(settings)) : Between(title, settings), 13));
        if (flashFiles.Count == 0) sections.Children.Add(FlashEmpty());
        else
        {
            sections.Children.Add(FlashList());
            if (flashPlan is { } plan) sections.Children.Add(FlashLayout(plan));
            else if (flashIssue.Length > 0)
                sections.Children.Add(Box(Cols((-1, Anchor(I("\uE7BA", 17, Red), 0, 0, 10)),
                    (1, V(3, Wrap(flashIssue, 14, Red), Wrap("可点击 BIN 起始地址重新设置，或移除冲突的文件。", 13)))),
                    dark ? "402623" : "FFF2F0", 13));
        }
        if (flashResults.Length != 0 && !FlashRunning)
        {
            string rows = string.Join("\n", flashResults.Select(s =>
                $"#{s.Index:D3}  0x{s.Address:X8}   {s.CheckedBytes,8:N0} B    " +
                (flashVerify ? "仅比对镜像" : $"保留 {s.RetainedBytes:N0} B")));
            sections.Children.Add(Panel(V(8, Between(T("回读校验记录", 15, true), Badge($"{flashResults.Length} 个区域通过")),
                Wrap("仅列出已完整比对的区域。可选中并复制。", 12),
                new ScrollViewer { Content = FlashText(rows), MaxHeight = 154 }), 12));
        }
        return sections;
    }

    private FrameworkElement FlashEmpty()
    {
        var actions = H(10, Allow(Btn("添加固件", ImportFlash, "\uE8E5", "blue"), FlashEditable));
        if (!flashReal) actions.Children.Add(Allow(Btn("运行示例", FlashExample, "\uE768"), FlashEditable));
        var body = V(11, Center(Sized(Box(Center(I("\uE8B7", 28, Blue)), Soft, 0, 14), 60, 60)),
            Center(T("将固件拖到这里", 19, true)),
            Center(Wrap("可同时添加 BOOT、APP 和参数文件，逐个设置 BIN 基址。")),
            Center(Anchor(actions, 0, 5, 0, 5)), Center(Small("BIN    /    HEX    /    IHEX    /    ELF    /    AXF")));
        return Panel(body, tall ? 46 : 24);
    }

    private FrameworkElement FlashList()
    {
        var actions = H(5);
        if (flashExample) actions.Children.Add(Allow(Btn("运行示例", FlashExample, "\uE768", "link"), FlashEditable));
        else
        {
            var reload = Btn("重载", ReloadFlash, "\uE72C", "link");
            ToolTipService.SetToolTip(reload, "从磁盘重新读取全部文件，保留每个 BIN 的基址");
            actions.Children.Add(Allow(reload, FlashEditable));
        }
        actions.Children.Add(Allow(Btn("清空", ClearFlash, "", "link"), FlashEditable));
        actions.Children.Add(Allow(Btn("添加固件", ImportFlash, "\uE710"), FlashEditable &&
            (flashExample || flashFiles.Count < LyLinkFlashImage.MaxFiles)));
        var list = V(7, Between(H(8, T("固件分区", 16, true),
            Badge(flashExample ? $"示例 · {flashFiles.Count}" : $"{flashFiles.Count} / {LyLinkFlashImage.MaxFiles}")), actions));
        if (flashReloadNote.Length > 0) list.Children.Add(Wrap(flashReloadNote, 13, Blue));
        Grid Row(FrameworkElement name, FrameworkElement start, FrameworkElement end, FrameworkElement size,
            FrameworkElement count, FrameworkElement digest, FrameworkElement tools) =>
            Cols((1, name), (-1, Sized(start, narrow ? 126 : 148)), (-1, Sized(end, tight ? 0 : narrow ? 113 : 138)),
                (-1, Sized(size, narrow ? 88 : 110)), (-1, Sized(count, tight ? 0 : 72)),
                (-1, Sized(digest, narrow ? 0 : 155)), (-1, Sized(tools, 78)));
        list.Children.Add(Row(Small("文件名"), Small("起始地址"), Small("末地址"), Small("数据量"),
            Small("段数"), Small("文件 SHA-256"), Small("操作")));
        list.Children.Add(Rule());
        for (int i = 0; i < flashFiles.Count; i++)
        {
            int index = i;
            var file = flashFiles[i];
            var color = FlashColor(i);
            var name = T(file.Name, 13, true);
            var digest = file.Digest;
            var path = flashExample ? file.Name : flashPaths[i];
            ToolTipService.SetToolTip(name, $"{path}\n{FlashSummary(file)}\nSHA-256  {digest}");
            var label = Cols((-1, Anchor(Center(Sized(Box(Center(T($"{i + 1}", 12, true, dark ? color : "FFFFFF")),
                dark ? "354152" : color, 0, 5), 23, 23)), 0, 0, 9)), (1, Anchor(name, 0, 0, 6)));
            string first = $"0x{file.Blocks[0].Address:X8}";
            bool editable = !flashExample && IsBin(file);
            FrameworkElement start = Mono(first, 14, Ink);
            if (editable)
            {
                var edit = Btn("", () => SetFlashBase(index), "", "link", $"设置 #{index + 1} {file.Name} 的 BIN 基址");
                edit.Content = H(6, Mono(first, 14, Blue), I("\uE70F", 12, Blue));
                edit.Padding = new(0);
                start = H(0, Allow(edit, FlashEditable));
            }
            var end = Mono($"0x{file.Blocks[^1].End - 1:X8}", 14, Muted);
            if (file.Blocks.Length > 1) ToolTipService.SetToolTip(end, $"{file.Blocks.Length} 个数据段，详见固件详情");
            var tools = H(5, Allow(Btn("", () => ShowFlashRanges(index), "\uE946", "flat", $"查看 #{index + 1} {file.Name} 详情"), !busy),
                Allow(Btn("", () => RemoveFlash(index), "\uE711", "flat", $"移除 #{index + 1} {file.Name}"), FlashEditable));
            var sha = Mono(digest[..12] + "…", 13, Muted);
            ToolTipService.SetToolTip(sha, digest);
            list.Children.Add(Row(label, start, end, T(FlashSize(file.Blocks.Sum(b => b.Data.Length)), 13),
                T($"{file.Blocks.Length:N0}", 13), sha, tools));
        }
        return Panel(list, 14);
    }

    private FrameworkElement FlashLayout(LyLinkFlashPlan plan)
    {
        var row = Between(H(9, T("Flash 布局", 16, true), Badge($"{plan.Image.Blocks.Length} 段")),
            Allow(Btn("地址详情", () => ShowFlashRanges(), "\uE8A5", "link"), !busy));
        var metrics = Cols((1, V(3, Small("镜像数据"), T(FlashSize(plan.DataBytes), 17, true, Blue))),
            (1.35, V(3, Small($"烧录擦除 · {plan.Sectors.Length} {FlashUnit}"), T(FlashSize(plan.EraseBytes), 17, true))),
            (1, V(3, Small("保留并写回"), T(FlashSize(plan.PreserveBytes), 17, true, Gold))),
            (1, V(3, Small("未涉及"), T(FlashSize(plan.Capacity - plan.EraseBytes), 17, true, Muted))));
        var legend = H(14, H(6, Dot(Blue), Small("按文件分色")), H(6, Dot(KeepColor), Small("同区保留")), H(6, Dot(Line), Small("未涉及")));
        var layout = V(10, row, metrics, FlashMap(plan), Between(legend, Small($"镜像占比  {100d * plan.DataBytes / plan.Capacity:0.##}%")));
        if (plan.EraseBytes == plan.Capacity)
            layout.Children.Add(Wrap("烧录将擦写全部片内 Flash，请先备份。", 13, Red));
        return Panel(layout, 14);
    }

    private FrameworkElement FlashMap(LyLinkFlashPlan plan)
    {
        const int origin = LyLinkFlashImage.FlashBase;
        const double height = 24;
        var map = new Grid { Height = height, Background = B(Line), CornerRadius = new(5) };
        // Use immutable address snapshots: an old view may still receive a layout event.
        void Layer(string color, (int Address, int End)[] ranges)
        {
            var paint = new Microsoft.UI.Xaml.Shapes.Path { Fill = B(color), IsHitTestVisible = false };
            map.Children.Add(paint);
            map.SizeChanged += (_, e) =>
            {
                double width = e.NewSize.Width;
                if (width <= 0) return;
                var geometry = new GeometryGroup();
                double x = -1, right = -1;
                void Flush()
                {
                    if (x < 0) return;
                    geometry.Children.Add(new RectangleGeometry
                    { Rect = new Windows.Foundation.Rect(x, 0, Math.Max(1, right - x), height) });
                }
                foreach (var (address, end) in ranges)
                {
                    double left = Math.Floor((address - origin) * width / plan.Capacity);
                    if (left > right) { Flush(); x = left; }
                    right = Math.Ceiling((end - origin) * width / plan.Capacity);
                }
                Flush();
                paint.Data = geometry;
            };
        }
        Layer(KeepColor, plan.Ranges.Select(r => (r.Address, r.End)).ToArray());
        for (int i = 0; i < flashFiles.Count; i++)
            Layer(FlashColor(i), flashFiles[i].Blocks.Select(b => (b.Address, b.End)).ToArray());
        var ticks = new Grid { IsHitTestVisible = false };
        int count = plan.Chip == LyLinkFlashChip.STM32F103RC ? 16 : 32;
        for (int i = 0; i < count; i++)
        {
            ticks.ColumnDefinitions.Add(new ColumnDefinition());
            bool boundary = plan.Chip == LyLinkFlashChip.STM32F103RC || i is 1 or 2 or 3 or 4 or 8 or 16 or 24;
            // A tiny parameter block can be only one pixel wide at a sector boundary.
            if (i > 0 && boundary) Add(ticks, new Border { HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom, Height = 7, Width = 1, Background = B(Card) }, i);
        }
        map.Children.Add(ticks);
        AutomationProperties.SetName(map, $"镜像 {plan.DataBytes} 字节，烧录擦除 {plan.EraseBytes} 字节。");
        var files = flashFiles.ToArray();
        var addressHint = new ToolTip();
        ToolTipService.SetToolTip(map, addressHint);
        map.PointerMoved += (_, e) =>
        {
            if (map.ActualWidth <= 0) return;
            int address = origin + Math.Clamp((int)(e.GetCurrentPoint(map).Position.X / map.ActualWidth * plan.Capacity), 0, plan.Capacity - 1);
            var unit = plan.Sectors.FirstOrDefault(s => s.Address <= address && address < s.End);
            var file = files.FirstOrDefault(f => f.Blocks.Any(b => b.Address <= address && address < b.End));
            addressHint.Content = $"0x{address:X8}  ·  " + (unit == null ? "未涉及" :
                $"{FlashUnit} {unit.Index}  ·  {file?.Name ?? "保留并写回"}");
        };
        return V(5, map, Between(Mono("0x08000000", 12, Muted), Mono($"0x{origin + plan.Capacity - 1:X8}", 12, Muted)));
    }

    private FrameworkElement FlashOperation()
    {
        string block = FlashBlocker();
        bool enabled = FlashEditable && flashPlan != null && block.Length == 0;
        var commands = H(8);
        if (FlashRunning)
        {
            var stop = Btn(flashStop!.IsCancellationRequested ? "正在停止…" : "取消任务",
                () => { flashStop?.Cancel(); Render(); }, "\uE71A", "red");
            commands.Children.Add(Allow(stop, !flashStop.IsCancellationRequested));
        }
        else
        {
            var verify = Btn("只校验", () => StartFlash(true), "\uE73E");
            ToolTipService.SetToolTip(verify, "仅读取并比较镜像数据，不停核、不擦写");
            commands.Children.Add(Allow(verify, enabled));
            commands.Children.Add(Allow(Btn(flashReal ? "开始烧录" : "模拟烧录", () => StartFlash(false), "\uE768",
                flashReal ? "red" : "blue"), enabled));
        }
        var percent = T("", 16, true, Blue);
        var caption = T(flashVerify ? "只读校验" : "烧录进度", 15, true);
        var progress = new ProgressBar { Height = 7, Minimum = 0, Maximum = 100, Foreground = B(Blue) };
        AutomationProperties.SetName(progress, "总进度");
        var line = Wrap("", 13);
        line.IsTextSelectionEnabled = true;
        var offset = Mono("", 13, Muted);
        var area = V(8, Between(H(10, caption, percent), commands), progress, Between(line, offset));
        string readyTitle = flashStale ? "等待重载" :
            flashFiles.Count == 0 ? "等待固件" :
            flashPlan == null ? "请检查分区" :
            block.Length != 0 ? "等待就绪" : "准备就绪";
        if (flashStale) area.Children.Add(Wrap(block, 13, Red));
        else if (!FlashRunning && block.Length > 0)
            area.Children.Add(Between(Wrap(block, 13, Gold), flashReal ?
                Link("前往调试接口", () => { page = 5; Render(); }) : Link("前往变量追踪", () => { page = 6; Render(); })));
        refresh.Add(() =>
        {
            var p = Volatile.Read(ref flashUpdate);
            bool finished = p?.Phase == LyLinkFlashPhase.Complete && !FlashRunning;
            bool success = !flashFailed && finished;
            bool idle = !FlashRunning && flashResult.Length == 0;
            string unit = p == null ? "" : $"{FlashUnit} {p.Sector}";
            int amount = p?.Percent ?? 0;
            caption.Text = idle ? readyTitle : flashVerify ? "只读校验" : "烧录进度";
            percent.Text = idle || (!FlashRunning && p == null) ? "" : $"{amount}%";
            progress.Visibility = idle || (!FlashRunning && p == null) ? Visibility.Collapsed : Visibility.Visible;
            progress.Value = amount;
            var tone = flashFailed ? Red : success ? Green : Blue;
            percent.Foreground = progress.Foreground = B(tone);
            line.Text = flashResult.Length > 0 ? flashResult :
                FlashRunning ? flashStop?.IsCancellationRequested == true ?
                    flashVerify ? "正在停止只读校验…" : "等待当前区域写回和校验结束，请勿断电…" :
                    p == null ? "正在核对目标…" : $"{p.Message}   ·   已校验 {FlashSize(p.VerifiedBytes)}" :
                flashIssue.Length > 0 ? "分区未通过检查，已暂停烧录与校验。" :
                flashReal ? "只校验不会停核或擦写。烧录前请备份，完成后手动复位。" :
                "可先模拟烧录，再用「只校验」比对模拟 Flash。";
            line.Foreground = B(flashFailed ? Red : success ? Green : Muted);
            offset.Text = p != null && FlashRunning ? $"    {unit}  ·  0x{p.Address:X8}" : "";
        });
        return Panel(area, 13);
    }
}
