using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement MemoryPage()
    {
        var mode = Segments(["模拟", "实机"], memoryReal ? 1 : 0, i => SelectMemoryMode(i == 1));
        mode.IsHitTestVisible = MemoryIdle;
        mode.Opacity = MemoryIdle ? 1 : .55;
        var title = H(8, T("内存查看器", 17, true), Badge("SRAM"));
        var read = Allow(Btn(memoryReal ? "读取 SRAM" : MemoryHasData ? "重新读取" : "读取示例",
            StartMemoryRead, "\uE8A5", "blue"), MemoryIdle && MemoryBlocker() == "");
        var save = Allow(Btn("导出 BIN", SaveMemory, "\uE74E"), MemoryIdle && MemoryHasData);
        var controls = H(7, mode, read, save);
        var bar = V(7, tight ? V(8, title, Left(controls)) : Between(title, controls));
        if (MemoryRunning)
        {
            var text = T(memoryWriting ? "核对原值、写入并回读…" : "正在核对目标…", 13, true, Blue);
            if (memoryWriting) bar.Children.Add(text);
            else
            {
                var progress = new ProgressBar { Height = 5, Maximum = Math.Max(1, mcu?.RamSize ?? 4096) };
                refresh.Add(() =>
                {
                    text.Text = $"读取进度   {memoryDone:N0} / {progress.Maximum:N0} B";
                    progress.Value = memoryDone;
                });
                bar.Children.Add(Between(V(6, text, progress), Anchor(Btn("取消读取", CancelMemory, "", "red"), 12)));
            }
        }
        else if (MemoryBlocker() is { Length: > 0 } why) bar.Children.Add(Wrap(why, 13, Gold));
        else if (memoryNote.Length > 0) bar.Children.Add(Wrap(memoryNote, 13, Green));
        else bar.Children.Add(Wrap(memoryReal ? "仅访问核实后的片内主 SRAM，调试接口由当前任务独占。" :
            "离线浏览、搜索和编辑示例数据。模拟修改保留到会话结束。", 13));
        var content = V(10, Panel(bar, 13));
        if (memorySnapshot is not { } snap)
        {
            content.Children.Add(Panel(V(11, Center(I("\uE950", 29, Blue)), Center(T("读取内存快照", 18, true)),
                Center(Wrap(memoryReal ? "请先识别 STM32F103RC 或 STM32F407VE，然后读取主 SRAM。" :
                    "示例含 UTF-8 文本 SENSOR、整数 600 与浮点数 25.5。", 14)),
                Center(Wrap("可按地址跳转、查看小端数值，在写入前核对新旧字节。", 13))), 34));
            return content;
        }
        var info = V(4, T($"{snap.Serial}    ·    {snap.Target.Model}    ·    快照 {snap.Time:HH:mm:ss}", 14, true),
            Mono($"0x{snap.Start:X8} – 0x{snap.End - 1:X8}   ·   {snap.Length:N0} B", 13, Blue));
        var summary = V(8, Between(info, Allow(Btn("跳转地址", JumpMemory, "\uE8A7"), MemoryIdle)));
        if (!snap.Simulated && (memoryRevision != targetRevision || snap.Serial != session?.Hid.Serial || snap.Target != mcu))
            summary.Children.Add(Wrap("原会话或目标已变化，仅可浏览旧快照。请先重新读取。", 13, Gold));
        summary.Children.Add(Rule());
        var query = new TextBox
        {
            Text = memoryQuery, PlaceholderText = "输入查找内容", MaxLength = 768, IsEnabled = MemoryIdle,
            FontFamily = new("Consolas"), FontSize = 13
        };
        query.TextChanged += (_, _) => memoryQuery = query.Text;
        query.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            SearchMemory();
        };
        var kind = Select("查找类型", MemoryTypes, memorySearchType, i => memorySearchType = i, 103);
        kind.IsEnabled = MemoryIdle;
        var find = H(4, Allow(Btn("查找", SearchMemory, "\uE721", "blue"), MemoryIdle),
            Allow(Link("清除", () => { memoryQuery = ""; ResetMemorySearch(); error = ""; Render(); }), MemoryIdle));
        summary.Children.Add(Cols((-1, Anchor(kind, 0, 0, 7)), (1, query), (-1, Anchor(find, 7))));
        if (memoryPattern.Length != 0)
        {
            void Step(int delta)
            {
                if (memoryMatches.Length == 0 || !MemoryIdle) return;
                memoryHit = (memoryHit + delta + memoryMatches.Length) % memoryMatches.Length;
                MoveMemory(memoryMatches[memoryHit]);
            }
            var result = memoryMatches.Length == 0 ? T("无匹配结果", 13, true, Gold) :
                T($"{memoryHit + 1:N0} / {memoryMatches.Length:N0}   ·   0x{memoryMatches[memoryHit]:X8}", 13, true, Blue);
            bool enable = MemoryIdle && memoryMatches.Length > 0;
            summary.Children.Add(Between(V(2, Small(memorySearchLabel), result), H(3,
                Allow(Btn("", () => Step(-1), "\uE76B", "flat", "上一个匹配"), enable),
                Allow(Btn("", () => Step(1), "\uE76C", "flat", "下一个匹配"), enable))));
        }
        var hex = MemoryGrid(snap);
        var details = MemoryValues(snap);
        summary.Children.Add(Rule());
        summary.Children.Add(narrow ? V(10, hex, Rule(), details) :
            Cols((1, Anchor(hex, 0, 0, 14)), (-1, VRule()), (-1, Anchor(Sized(details, 243), 14))));
        content.Children.Add(Panel(summary, 13));
        return content;
    }

    private FrameworkElement MemoryValues(LyLinkMemory snap)
    {
        var edit = Allow(Btn("编辑", EditMemory, "\uE70F", memoryReal ? "red" : ""), MemoryWritable(snap));
        var box = V(8, Between(T("数据解释", 15, true), edit), Mono($"0x{memoryCursor:X8}   ·   LE", 14, Blue));
        for (int i = 1; i < MemoryTypes.Length - 1; i++)
        {
            var value = Mono(snap.Format(memoryCursor, (LyLinkMemoryType)i), 14);
            value.IsTextSelectionEnabled = true;
            box.Children.Add(Between(Small(MemoryTypes[i]), value));
        }
        box.Children.Add(Wrap("从选中字节按小端解析。末尾不足一个值时显示横线。", 12));
        return box;
    }

    private FrameworkElement MemoryGrid(LyLinkMemory snap)
    {
        int width = tight ? 8 : 16, window = width * (tall ? 10 : 8);
        uint first = snap.Start + (memoryCursor - snap.Start) / (uint)window * (uint)window;
        long previous = (long)first - window, next = (long)first + window;
        Button Step(string icon, string hint, long at) => Allow(Btn("", () => MoveMemory((uint)at), icon, "flat", hint),
            MemoryIdle && at >= snap.Start && at < snap.End);
        var nav = H(2, Step("\uE76B", "上一页", previous),
            Mono($"{1 + (first - snap.Start) / window:N0} / {(snap.Length + window - 1) / window:N0}", 13),
            Step("\uE76C", "下一页", next));
        var heading = Between(T("HEX 与 ASCII", 15, true), nav);
        var grid = new Grid { ColumnSpacing = 1, RowSpacing = 2 };
        for (int i = 0; i < width + 2; i++)
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(i == 0 ? 82 : i == width + 1 ? width * 8.5 : 24) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Add(grid, Mono("ADDRESS", 12, Muted), 0);
        Add(grid, Mono("  ASCII", 12, Muted), width + 1);
        for (int i = 0; i < width; i++) Add(grid, Center(Mono($"+{i:X}", 12, Muted)), i + 1);
        int row = 0;
        var match = memoryMatches.Length > 0 ? memoryMatches[memoryHit] : (uint?)null;
        for (uint start = first; start < Math.Min((long)snap.End, first + window); start += (uint)width)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row++;
            Add(grid, Mono($"{start:X8}", 13, memoryCursor >= start && memoryCursor < start + width ? Blue : Muted), 0, row);
            var ascii = new char[width];
            for (int i = 0; i < width && start + i < snap.End; i++)
            {
                uint at = start + (uint)i;
                byte value = snap[at];
                bool selectedByte = memoryCursor == at;
                bool found = match.HasValue && at >= match.Value && at < match.Value + memoryPattern.Length;
                ascii[i] = value is >= 32 and <= 126 ? (char)value : '.';
                var button = new Button
                {
                    MinHeight = 0, MinWidth = 0, Padding = new(0), Width = 24, Height = 23, IsEnabled = MemoryIdle,
                    BorderThickness = new(0), CornerRadius = new(4),
                    Content = Mono($"{value:X2}", 13, selectedByte ? "FFFFFF" : found ? Blue : Ink),
                    Background = B(selectedByte ? "086CCB" : found ? Soft : Bg)
                };
                AutomationProperties.SetName(button, $"0x{at:X8}  {value:X2}");
                button.Click += (_, _) => MoveMemory(at);
                Add(grid, button, i + 1, row);
            }
            Add(grid, Mono("  " + new string(ascii).TrimEnd('\0'), 13, Muted), width + 1, row);
        }
        var scroll = new ScrollViewer
        {
            Content = Left(grid), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled
        };
        return V(7, heading, Box(scroll, Bg, 7, 6), Small("点击任一字节可查看数值或编辑。"));
    }
}
