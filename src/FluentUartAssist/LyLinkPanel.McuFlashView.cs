using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement McuFlashPage()
    {
        bool editable = !busy && !FlashRunning && !Tracing;
        var chip = Select("读取型号", ["STM32F103RC  ·  256 KiB", "STM32F407VE  ·  512 KiB"],
            (int)mcuRange.Chip, i => ChangeMcuMode((LyLinkFlashChip)i, mcuReal), 217);
        chip.IsEnabled = editable;
        var mode = Segments(["模拟", "实机"], mcuReal ? 1 : 0, i => ChangeMcuMode(mcuRange.Chip, i == 1));
        mode.IsHitTestVisible = editable;
        mode.Opacity = editable ? 1 : .55;
        var title = Cols((-1, Anchor(Sized(Box(Center(I("\uE7F8", 22, Blue)), Soft), 42, 42), 0, 0, 11)),
            (1, V(3, H(8, T("MCU Flash", 17, true), Badge("只读", Green, dark ? "1C4233" : "E4F8EF", true)),
                Small(mcuReal ? $"SWD  ·  {speed / 1000} kHz  ·  {mcu?.Model ?? "目标未识别"}"
                    : "仅读取模拟内存，不访问目标板"))));
        var source = H(10, chip, mode);
        var head = V(12, tight ? V(9, title, Left(source)) : Between(title, source), Rule());

        var all = LyLinkMcuFlashRange.Entire(mcuRange.Chip);
        var units = LyLinkMcuFlashRange.Layout(mcuRange.Chip);
        string label = mcuRange.Chip == LyLinkFlashChip.STM32F103RC ? "页" : "扇区";
        int selectedUnit = -1;
        string[] names = new string[units.Count + 1];
        names[0] = $"整片  ·  {FlashSize(all.Length)}";
        if (all == mcuRange) selectedUnit = 0;
        foreach (var unit in units)
        {
            names[unit.Index + 1] = $"{label} {unit.Index}    0x{unit.Address:X8}    {FlashSize(unit.Size)}";
            if (unit.Address == mcuRange.Address && unit.Size == mcuRange.Length) selectedUnit = unit.Index + 1;
        }
        var rangePicker = Select("选择读取范围", names, selectedUnit, i =>
        {
            if (i == 0) ChangeMcuRange(all);
            else ChangeMcuRange(new(all.Chip, units[i - 1].Address, units[i - 1].Size));
        }, tight ? 213 : 246);
        rangePicker.PlaceholderText = "自定义范围";
        rangePicker.IsEnabled = editable;
        var pick = H(7, rangePicker, Allow(Btn("自定义范围", CustomMcuRange, "\uE70F", "link"), editable));
        var controls = H(8);
        string blocker = McuFlashBlocker();
        if (mcuStop is { } stop)
        {
            controls.Children.Add(Allow(Btn(stop.IsCancellationRequested ? "正在取消…" : "取消任务",
                () => { CancelMcuFlash(); Render(); }, "\uE71A", "red"), !stop.IsCancellationRequested));
        }
        else
        {
            controls.Children.Add(Allow(Btn("快速抽样", () => StartMcuFlashRead(false, true)), editable && blocker.Length == 0));
            if (!mcuReal) controls.Children.Add(Allow(Btn("运行示例", () => StartMcuFlashRead(true), "\uE768"), editable));
            controls.Children.Add(Allow(Btn(mcuReal ? "读取 Flash" : "模拟读取", () => StartMcuFlashRead(),
                "\uE896", "blue"), editable && blocker.Length == 0));
        }
        head.Children.Add(tight ? V(8, Left(pick), Left(controls)) : Between(pick, controls));
        head.Children.Add(Between(Mono(Bounds(mcuRange.Address, mcuRange.End), 13), T($"{mcuRange.Length:N0} B", 13, true, Blue)));
        if (McuFlashRunning)
        {
            var bar = new ProgressBar { Height = 6, Maximum = mcuRange.Length, Foreground = B(Blue),
                IsIndeterminate = mcuJob is not ("模拟读取" or "实机读取") };
            AutomationProperties.SetName(bar, mcuJob);
            var message = Small(mcuJob);
            head.Children.Add(V(5, bar, message));
            refresh.Add(() =>
            {
                bar.Value = mcuDone;
                message.Text = bar.IsIndeterminate ? $"{mcuJob}…" : mcuDone == 0 ? $"{mcuJob} · 准备中…" :
                    mcuDone == mcuRange.Length ? "正在核对读取结果…" :
                    $"{mcuJob}  ·  {100 * mcuDone / mcuRange.Length}%  ·  {mcuDone:N0} / {mcuRange.Length:N0} B";
            });
        }
        else
        {
            if (blocker.Length > 0)
                head.Children.Add(Between(Wrap(blocker, 13, Gold), Link(Tracing ? "查看追踪" : listening ? "查看监听" : "调试接口",
                    () => { page = Tracing ? 6 : listening ? 3 : 5; Render(); })));
            if (mcuStatus.Length > 0) head.Children.Add(Wrap(mcuStatus, 13, Muted));
        }

        var stack = V(10, Panel(head, 14));
        if (McuFlashHasData) stack.Children.Add(McuMap());
        if (mcuSamples != null) return stack;
        if (mcuSnapshot is not { } snapshot)
        {
            if (!McuFlashRunning)
            {
                var empty = V(11, Center(Sized(Box(Center(I("\uE8A5", 26, Blue)), Soft, 0, 13), 58, 58)),
                    Center(T("读取片内 Flash 快照", 18, true)),
                    Center(Wrap("选择整片、单页或指定地址。读取后可查看 HEX 和 ASCII，导出 BIN 或 Intel HEX。")),
                    Center(Wrap(mcuReal ? "读取不暂停内核，目标自行擦写会影响快照一致性。" :
                        "点「运行示例」查看文件差异，也可先模拟烧录，再读取同一型号的模拟内存。")));
                stack.Children.Add(Panel(empty, tall ? 45 : 24));
            }
            return stack;
        }

        bool enabled = !busy && !FlashRunning;
        var save = H(7, Allow(Btn("备份 BIN", () => ExportMcuSnapshot(false), "\uE74E"), enabled),
            Allow(Btn("导出 HEX", () => ExportMcuSnapshot(true), "\uE8E5"), enabled),
            Allow(Btn("", () => { if (McuIdle) { ClearMcuSnapshot(); error = ""; Render(); } },
                "\uE711", "flat", "清除快照"), enabled));
        var summary = V(4, T($"{snapshot.Source}   ·   {snapshot.CapturedAt:HH:mm:ss}   ·   {FlashSize(snapshot.Range.Length)}", 14, true),
            Mono($"{Bounds(snapshot.Range.Address, snapshot.Range.End)}    CRC32  {snapshot.Crc32:X8}", 13, Blue));
        var card = V(10, tight ? V(9, summary, Left(save)) : Between(summary, save));
        if (mcuRange != snapshot.Range) card.Children.Add(Wrap("当前选择的读取范围已改变。下方浏览、比较和导出仍使用上次快照。", 13, Gold));
        var hex = McuHexBrowser(snapshot, enabled);
        var comparison = McuCompareView(snapshot, enabled, label);
        card.Children.Add(Rule());
        card.Children.Add(narrow ? V(12, hex, Rule(), comparison) :
            Cols((1, Anchor(hex, 0, 0, 13)), (-1, VRule()), (-1, Anchor(Sized(comparison, 274), 13))));
        stack.Children.Add(Panel(card, 14));
        return stack;
    }

    private FrameworkElement McuMap()
    {
        var current = mcuSnapshot;
        var cells = LyLinkFlashSurvey.Measure(mcuRange.Chip, McuBlockSize,
            mcuSamples ?? [new FlashBlock(current!.Range.Address, current.ToBin())], mcuComparison);
        var size = Select("占用图每格大小", ["2 KiB", "4 KiB", "8 KiB", "16 KiB", "32 KiB"], mcuStepIndex,
            i => { mcuStepIndex = i; Render(); }, 108);
        size.IsEnabled = McuIdle;
        var grid = new Grid { ColumnSpacing = 3, RowSpacing = 3 };
        int cols = Math.Min(cells.Length, tight ? 16 : 32);
        for (int i = 0; i < cols; i++) grid.ColumnDefinitions.Add(new());
        int index = 0;
        foreach (var cell in cells)
        {
            int a = cell.Address;
            var info = $"{Bounds(a, a + cell.Length)}  ·  {cell.State}\n已读 {cell.Read:N0} B  ·  非 FF {cell.NonFF:N0} B  ·  差异 {cell.Differences:N0} B";
            if (cell.Sections.Length != 0) info += "\n" + cell.Sections;
            var button = Allow(Btn("", () =>
            {
                if (current != null && cell.Read > 0) SelectMcuAddress(current, cell.First ?? Math.Max(current.Range.Address, a));
                else if (McuIdle) { mcuRange = new(mcuRange.Chip, a, cell.Length); StartMcuFlashRead(); }
            }, "", "flat", info), McuIdle);
            button.MinWidth = 0; button.MinHeight = 0; button.Height = 18; button.Padding = new(0);
            string mark = cell.Read == 0 ? "·" : cell.Differences > 0 ? "!" : cell.Read < cell.Length ? (cell.NonFF > 0 ? "≈" : "?") : cell.NonFF > 0 ? "+" : "–";
            button.Content = T(mark, 12, true, cell.Read == 0 ? Muted : "FFFFFF");
            button.Background = B(cell.Read == 0 ? Bg : cell.Differences > 0 ? "B23835" :
                cell.Read < cell.Length ? "916110" : cell.NonFF > 0 ? "0566B4" : "50667B");
            if (index % cols == 0) grid.RowDefinitions.Add(new());
            Add(grid, Fill(button), index % cols, index / cols); index++;
        }
        return Panel(V(7, Between(H(8, T("占用分布", 15, true), Badge($"{cells.Sum(x => x.Read):N0} B 已读")), size),
            grid, Wrap("· 未读     ? 抽样未发现     ≈ 抽样有数据     – 全 FF     + 有数据     ! 差异", 12),
            Wrap("每格按地址递增。悬停查看范围和文件加载段。点击已读格定位，其他格将重新读取并替换快照。", 12)), 13);
    }

    private FrameworkElement McuHexBrowser(LyLinkMcuFlash snapshot, bool enabled)
    {
        int width = tight ? 8 : 16;
        int window = width * (tall ? 10 : 7);
        var range = snapshot.Range;
        int first = range.Address + (mcuCursor - range.Address) / window * window;
        int last = Math.Min(range.End, first + window);
        Button Step(string glyph, string label, int address) => Allow(Btn("",
            () => SelectMcuAddress(snapshot, address), glyph, "flat", label), enabled && address >= range.Address && address < range.End);
        var nav = H(4, Step("\uE76B", "上一页", first - window),
            Mono($"{1 + (first - range.Address) / window:N0} / {(range.Length + window - 1) / window:N0}", 13),
            Step("\uE76C", "下一页", first + window), Allow(Link("跳转地址", JumpMcuAddress), enabled));
        var heading = Between(T("十六进制", 15, true), nav);
        var addressLine = Mono("", 13, Ink);
        addressLine.IsTextSelectionEnabled = true;
        addressLine.TextTrimming = TextTrimming.None;
        addressLine.LineHeight = 21;
        void AddText(string value, string color, bool bold = false)
        {
            var run = new Run { Text = value, Foreground = B(color) };
            if (bold) run.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            addressLine.Inlines.Add(run);
        }
        AddText("ADDRESS    " + string.Join(" ", Enumerable.Range(0, width).Select(n => $"+{n:X}")) + "  ASCII", Muted);
        for (int a = first; a < last; a += width)
        {
            int count = Math.Min(width, last - a);
            AddText($"\n{a:X8}   ", mcuCursor >= a && mcuCursor < a + count ? Blue : Muted);
            var ascii = new char[count];
            for (int j = 0; j < count; j++)
            {
                int at = a + j;
                byte value = snapshot[at];
                bool diff = mcuComparison?.Expected(at) is byte b && b != value;
                bool active = mcuCursor == at;
                AddText($"{value:X2} ", diff ? Red : active ? Blue : Ink, active || diff);
                ascii[j] = value is >= 32 and < 127 ? (char)value : '.';
            }
            AddText(new string(' ', 1 + 3 * (width - count)) + new string(ascii), Muted);
        }
        var scroller = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = Left(addressLine)
        };
        string reference = mcuComparison == null ? "" : mcuComparison.Expected(mcuCursor) is byte expected
            ? $"    文件  {expected:X2}" : "    文件未覆盖";
        var detail = Mono($"0x{mcuCursor:X8}    快照  {snapshot[mcuCursor]:X2}{reference}", 13, Blue);
        detail.IsTextSelectionEnabled = true;
        return V(7, heading, Box(scroller, Bg, 9, 6), detail);
    }

    private FrameworkElement McuCompareView(LyLinkMcuFlash snapshot, bool enabled, string label)
    {
        var compare = Allow(Btn("比较文件", CompareMcuFile, "\uE8E5"), enabled);
        var current = Allow(Btn("比较烧录镜像", CompareMcuImage, "", "link"), enabled && !flashStale &&
            flashPlan?.Chip == snapshot.Range.Chip && !(flashExample && mcuReal));
        ToolTipService.SetToolTip(current, "使用「在线烧录」已载入的同型号镜像，不重新读取磁盘文件");
        var panel = V(8, H(5, compare, current));
        if (mcuComparison is not { } diff)
        {
            panel.Children.Add(T("对照固件", 15, true));
            panel.Children.Add(Wrap("选择 BIN、Intel HEX、ELF / AXF 文件，或使用「在线烧录」里同一型号的镜像。", 13));
            panel.Children.Add(Wrap($"按{label}汇总差异，只比较相同地址的数据，跳过镜像空洞。", 13));
            return panel;
        }
        var name = T(diff.Name, 14, true);
        ToolTipService.SetToolTip(name, $"{diff.Name}\nSHA-256  {diff.Digest}");
        panel.Children.Add(Between(name, Allow(Btn("", () =>
        {
            if (!McuIdle || mcuComparison != diff) return;
            mcuComparison = null;
            mcuStatus = mcuReferencePath = "";
            Render();
        }, "\uE711", "flat", "清除比较结果"), enabled)));
        panel.Children.Add(Wrap($"已比较 {diff.Compared:N0} B  ·  " + (diff.Different > 0 ? $"差异 {diff.Different:N0} B" :
            diff.ImageMatches ? "镜像数据一致" : "范围内一致"), 13, diff.Different > 0 ? Red : diff.ImageMatches ? Green : Gold));
        if (diff.Outside > 0) panel.Children.Add(Wrap($"另有 {diff.Outside:N0} B 在快照外，未比较。", 13, Gold));
        if (diff.Different == 0) return panel;
        Button Navigate(bool backwards)
        {
            int? address = diff.NextDifference(mcuCursor, backwards);
            return Allow(Btn(backwards ? "上一处" : "下一处", () =>
            {
                if (address is int a) SelectMcuAddress(snapshot, a);
            }, backwards ? "\uE76B" : "\uE76C"), enabled && address != null);
        }
        panel.Children.Add(H(7, Navigate(true), Navigate(false)));
        panel.Children.Add(Small($"差异{label}  ·  点击定位首个差异"));
        var rows = V(2);
        foreach (var unit in diff.Units)
        {
            if (unit.First is not int address) continue;
            var link = Allow(Btn("", () => SelectMcuAddress(snapshot, address), "", "flat",
                $"{label} {unit.Sector.Index} · 0x{address:X8} · {unit.Different:N0} B"), enabled);
            link.Content = Cols((-1, Sized(T($"{label} {unit.Sector.Index}", 13), 59)),
                (1, Mono($"0x{address:X8}", 13, Blue)), (-1, T($"{unit.Different:N0} B", 13, true, Red)));
            link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            rows.Children.Add(Fill(link));
        }
        panel.Children.Add(new ScrollViewer { MaxHeight = tall ? 140 : 104, Content = rows });
        return panel;
    }
}
