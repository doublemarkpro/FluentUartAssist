using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    FrameworkElement MemoryComparison(LyLinkMemory snap)
    {
        bool marked = memoryBookmarks.Contains(memoryCursor);
        var save = Allow(Btn(memoryBaseline == null ? "设为基准" : "更新基准", () =>
        {
            if (!MemoryIdle) return;
            memoryBaseline = snap;
            memoryDiff = [];
            Render();
        }, "\uE8B2"), MemoryIdle);
        var mark = Allow(Btn(marked ? "移除书签" : "添加书签", () =>
        {
            if (!MemoryIdle) return;
            if (marked) memoryBookmarks.Remove(memoryCursor);
            else if (memoryBookmarks.Count >= 32) { Warn("最多保留 32 个地址书签。"); return; }
            else memoryBookmarks.Add(memoryCursor);
            Render();
        }, "\uE8A4", "flat"), MemoryIdle);
        var bookmarks = memoryBookmarks.ToArray();
        var jump = Select("地址书签", bookmarks.Select(a => $"0x{a:X8}").ToArray(), -1, i => MoveMemory(bookmarks[i]), 142);
        jump.PlaceholderText = $"书签 · {bookmarks.Length}";
        jump.IsEnabled = MemoryIdle && bookmarks.Length > 0;
        var block = V(6, Between(save, H(6, mark, jump)));
        if (memoryBaseline is not { } baseline)
        {
            block.Children.Add(Wrap("设置基准后，下一次读取或写入回读会标记变化的字节。", 12));
            return block;
        }

        void Difference(bool previous)
        {
            if (memoryDiff.Length == 0 || !MemoryIdle) return;
            int i = Array.BinarySearch(memoryDiff, memoryCursor);
            int start = i < 0 ? ~i : i;
            int index = previous ? start - 1 : start + (i >= 0 ? 1 : 0);
            MoveMemory(memoryDiff[(index + memoryDiff.Length) % memoryDiff.Length]);
        }
        uint length = Math.Min(baseline.End, snap.End) - Math.Max(baseline.Start, snap.Start);
        block.Children.Add(Between(Wrap($"基准 {baseline.Time:HH:mm:ss.fff}  ·  已对比 {length:N0} B  ·  变化 {memoryDiff.Length:N0} B" +
            (length != baseline.Length || length != snap.Length ? "  ·  其余未比较" : ""), 13, memoryDiff.Length > 0 ? Gold : Green),
            H(4, Allow(Btn("", () => Difference(true), "\uE76B", "flat", "上一处变化"), memoryDiff.Length > 0 && MemoryIdle),
                Allow(Btn("", () => Difference(false), "\uE76C", "flat", "下一处变化"), memoryDiff.Length > 0 && MemoryIdle),
                Allow(Link("清除基准", () => { ClearMemoryBaseline(); Render(); }), MemoryIdle))));
        return block;
    }

    // Repaint the same small grid as the scrollbar moves, without allocating one control per SRAM byte.
    FrameworkElement MemoryGrid(LyLinkMemory snap)
    {
        int width = tight ? 8 : 16, rows = tall ? 10 : 8;
        int rowCount = (snap.Length + width - 1) / width;
        int topLimit = Math.Max(0, rowCount - rows);
        int top = Math.Clamp((int)(memoryCursor - snap.Start) / width - rows / 2, 0, topLimit);
        var scroll = new ScrollBar
        {
            Orientation = Orientation.Vertical, Minimum = 0, Maximum = topLimit, ViewportSize = rows, SmallChange = 1,
            LargeChange = rows, Value = top, IsEnabled = topLimit > 0 && MemoryIdle, Width = 14
        };
        AutomationProperties.SetName(scroll, "上下滚动内存地址");
        var position = Mono("", 12, Muted);
        var left = Btn("", () => scroll.Value = Math.Max(0, top - rows), "\uE76B", "flat", "上一页");
        var right = Btn("", () => scroll.Value = Math.Min(topLimit, top + rows), "\uE76C", "flat", "下一页");
        var heading = Between(T("HEX 与 ASCII", 15, true), H(3, left, position, right));
        var grid = new Grid { ColumnSpacing = 1, RowSpacing = 2 };
        for (int i = 0; i < width + 2; i++)
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(i == 0 ? 82 : i == width + 1 ? width * 8.6 + 14 : 24) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Add(grid, Mono("地址", 12, Muted), 0);
        Add(grid, Mono("  ASCII", 12, Muted), width + 1);
        for (int i = 0; i < width; i++) Add(grid, Center(Mono($"+{i:X}", 12, Muted)), i + 1);
        var rowLabels = new TextBlock[rows];
        var ascii = new TextBlock[rows, width];
        var buttons = new Button[rows, width];
        for (int r = 0; r < rows; r++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Add(grid, rowLabels[r] = Mono("", 13, Muted), 0, r + 1);
            var chars = H(0);
            for (int col = 0; col < width; col++)
            {
                var button = buttons[r, col] = new Button
                {
                    MinHeight = 0, MinWidth = 0, Padding = new(0), Width = 24, Height = 23, IsEnabled = MemoryIdle,
                    BorderThickness = new(0), CornerRadius = new(4), Content = Mono("", 13)
                };
                var ch = ascii[r, col] = Sized(Mono("", 13), 8.5);
                chars.Children.Add(ch);
                button.Click += (_, _) => { if (button.Tag is uint address) MoveMemory(address); };
                ch.Tapped += (_, _) => { if (button.Tag is uint address) MoveMemory(address); };
                Add(grid, button, col + 1, r + 1);
            }
            Add(grid, Anchor(chars, 12), width + 1, r + 1);
        }
        void Update()
        {
            top = (int)Math.Round(scroll.Value);
            left.IsEnabled = MemoryIdle && top > 0;
            right.IsEnabled = MemoryIdle && top < topLimit;
            position.Text = $"{top + 1:N0}–{Math.Min(top + rows, rowCount):N0} / {rowCount:N0} 行";
            uint? match = memoryMatches.Length > 0 ? memoryMatches[memoryHit] : null;
            for (int row = 0; row < rows; row++)
            {
                uint start = snap.Start + (uint)((top + row) * width);
                rowLabels[row].Text = start < snap.End ? $"{start:X8}" : "";
                rowLabels[row].Foreground = B(memoryCursor >= start && memoryCursor < start + width ? Blue : Muted);
                for (int col = 0; col < width; col++)
                {
                    uint at = start + (uint)col;
                    var ch = ascii[row, col];
                    var button = buttons[row, col];
                    button.Visibility = at < snap.End ? Visibility.Visible : Visibility.Collapsed;
                    if (at >= snap.End) { button.Tag = null; ch.Text = ""; continue; }
                    byte b = snap[at];
                    bool selectedByte = memoryCursor == at;
                    bool changed = memoryBaseline is { } baseline && baseline.Target.ContainsRam(at, 1) && baseline[at] != b;
                    bool found = match.HasValue && at >= match.Value && at < match.Value + memoryPattern.Length;
                    string foreground = changed ? Gold : found ? Blue : Ink;
                    var label = (TextBlock)button.Content;
                    label.Text = $"{b:X2}";
                    label.Foreground = B(selectedByte ? "FFFFFF" : foreground);
                    button.Background = B(selectedByte ? "086CCB" : changed ? (dark ? "493617" : "FFF0CA") : found ? Soft : Bg);
                    button.Tag = at;
                    AutomationProperties.SetName(button, $"0x{at:X8}  {b:X2}" + (changed ? " 已变化" : ""));
                    ch.Text = b is >= 32 and <= 126 ? ((char)b).ToString() : ".";
                    ch.Foreground = B(selectedByte || found ? Blue : changed ? Gold : Muted);
                }
            }
        }
        scroll.ValueChanged += (_, _) => Update();
        grid.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(grid).Properties.MouseWheelDelta;
            if (!MemoryIdle || delta == 0) return;
            int next = Math.Clamp(top - Math.Sign(delta) * 3, 0, topLimit);
            if (next == top) return;
            scroll.Value = next;
            e.Handled = true;
        };
        Update();
        var view = new ScrollViewer
        {
            Content = Left(grid), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled
        };
        return V(7, heading, Box(Between(view, scroll), Bg, 7, 6), Small("滚轮逐行浏览 · 点击字节或字符选中 · 金色标出与基准不同的字节。"));
    }
}
