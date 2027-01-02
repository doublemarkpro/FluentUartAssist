using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private bool BusAllowed(BusState state) => BusIdle && BusBlocker(state).Length == 0;

    private TextBox BusInput(string label, string draft, Action<string> changed, int length = 8, bool multi = false)
    {
        var box = new TextBox
        {
            Text = draft, FontFamily = new("Consolas"), FontSize = 14, MaxLength = length, IsEnabled = BusIdle,
            AcceptsReturn = multi, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        if (multi) { box.MinHeight = 65; box.MaxHeight = 124; }
        AutomationProperties.SetName(box, label);
        box.TextChanged += (_, _) => changed(box.Text);
        return box;
    }

    private static Grid BusFields(params (double size, FrameworkElement field)[] fields) =>
        Cols(fields.Select((item, index) => (item.size, (FrameworkElement)Anchor(item.field, 0, 0, index == fields.Length - 1 ? 0 : 10))).ToArray());

    private FrameworkElement BusField(string label, FrameworkElement box) => V(4, Small(label), box);

    private FrameworkElement BusHeader(BusState state)
    {
        bool spi = state == spiState;
        var title = H(9, T(spi ? "SPI 全双工" : "I²C 总线", 17, true),
            state.Real ? Badge("实机", Red, dark ? "45272B" : "FFF0F0", true) : Badge("模拟", Blue, Soft, true));
        var mode = Segments(["模拟", "实机"], state.Real ? 1 : 0, i =>
        {
            if (!BusIdle || state.Real == (i == 1)) return;
            state.Real = i == 1;
            state.ReadBack = false;
            state.Note = error = "";
            if (!spi) { i2cScanResult = null; i2cScanConnection = null; }
            Render();
        });
        mode.IsHitTestVisible = BusIdle;
        mode.Opacity = BusIdle ? 1 : .5;
        var header = V(7, Between(title, mode), Wrap(BusPins(spi), 13));
        if (BusRunning && busPage == state.Page)
        {
            var line = T("等待调试器应答…", 13, true, Blue);
            var data = Mono("", 13);
            var stop = Btn("停止", CancelBus, "\uE71A", "red");
            header.Children.Add(Between(V(4, line, data), stop));
            refresh.Add(() =>
            {
                if (busTransfers == 0 || state.Current is not { } item) return;
                line.Text = $"{item.Source}  ·  {item.Command.Label}  ·  已完成 {busTransfers:N0} 次";
                data.Text = $"RX   {item.RxHex}";
            });
        }
        else if (BusBlocker(state) is { Length: > 0 } why) header.Children.Add(Wrap(why, 13, Gold));
        else if (state.Note != "") header.Children.Add(Wrap(state.Note, 13, Green));
        else header.Children.Add(Wrap(state.Real ? "核对接线与目标设备，实机操作需确认本次命令。" :
            spi ? "模拟 JEDEC、状态和存储读取。其他命令按收发回环演示。" :
            "模拟地址 48、50、68。试试扫描并选择地址，或直接读取 48 的温度寄存器。", 13));
        return Panel(header, 13);
    }

    private FrameworkElement BusResult(BusState state)
    {
        var card = V(7);
        var item = state.Current;
        if (item == null)
        {
            card.Children.Add(T("收发结果", 15, true));
            card.Children.Add(Wrap("执行后显示原始字节、设备应答与耗时。", 13));
            return Panel(card, 13);
        }
        var status = item.Error == "" ? Badge(item.Status, Green, dark ? "1E4036" : "E6F6F0") :
            Badge("失败", Red, dark ? "45272B" : "FFF0F0");
        card.Children.Add(Between(H(8, T("上次操作", 15, true), status), Small($"{item.Time:HH:mm:ss.fff}  ·  {item.Elapsed.TotalMilliseconds:0.##} ms")));
        card.Children.Add(Wrap($"{item.Source}   ·   {item.Command.Label}", 13));
        if (item.Error != "") card.Children.Add(Wrap(item.Error, 13, Red));
        if (item.Command.TxHex.Length > 0) card.Children.Add(BusBytes(state, "TX", item.Command.TxHex, Muted));
        if (item.Rx.Length > 0) card.Children.Add(BusBytes(state, "RX", item.RxHex, Blue));
        if (item.Command.Kind != LyLinkBusKind.Scan && item.Rx.Length > 0 && !BusRunning) BusInspect(card, state, item);
        if (state == spiState && item.Rx.Length > 0)
        {
            string ascii = new(item.Rx.Select(b => b is >= 32 and <= 126 ? (char)b : '·').ToArray());
            var text = Mono("ASCII  " + ascii, 12, Muted);
            text.IsTextSelectionEnabled = true;
            card.Children.Add(text);
        }
        return Panel(card, 13);
    }

    private FrameworkElement BusBytes(BusState state, string role, string hex, string color)
    {
        var data = Mono(hex, 14, color);
        data.TextWrapping = TextWrapping.Wrap;
        data.TextTrimming = TextTrimming.None;
        data.IsTextSelectionEnabled = true;
        return Cols((-1, Anchor(T(role, 12, true, color), 0, 0, 14)),
            (1, Box(new ScrollViewer { Content = data, MaxHeight = 94 }, Bg, 7, 5)),
            (-1, Anchor(Allow(Btn("", () => CopyBus(state, hex), "\uE8C8", "flat", "复制 " + role), BusIdle), 4)));
    }

    private FrameworkElement BusHistory(BusState state)
    {
        const int rows = 6;
        var actions = H(4, Allow(Btn("导出 CSV", () => ExportBus(state), "\uE74E"), BusIdle && state.Total > 0),
            Allow(Link("清空", () => ClearBus(state)), BusIdle && state.Total > 0));
        var card = V(6, Between(H(8, T("操作历史", 15, true), Badge($"{state.Total:N0} 次")), actions));
        if (state.History.Count == 0)
        {
            card.Children.Add(Small("保留本页最近 500 次操作。"));
            return Panel(card, 13);
        }
        var list = V(2);
        var label = Small("");
        void Show()
        {
            list.Children.Clear();
            int first = state.Offset;
            int last = Math.Min(first + rows, state.History.Count);
            label.Text = $"第 {first + 1}–{last} 条   ·   已保留 {state.History.Count} 条";
            foreach (var entry in state.History.Skip(first).Take(rows))
            {
                async void Details()
                {
                    if (!BusIdle) return;
                    var body = Sized(V(9, T(entry.Source, 14, true), Wrap(entry.Command.Label),
                        Wrap($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff}   ·   {entry.Elapsed.TotalMilliseconds:0.##} ms", 13),
                        Wrap(entry.Status, 13, entry.Error == "" ? Green : Red)), 381);
                    foreach (var (role, value) in new[] { ("TX", entry.Command.TxHex), ("RX", entry.RxHex) })
                    {
                        if (value.Length == 0) continue;
                        var data = Wrap(value, 13, Ink);
                        data.IsTextSelectionEnabled = true;
                        body.Children.Add(T(role, 13, true, Blue));
                        body.Children.Add(new ScrollViewer { Content = data, MaxHeight = 112 });
                    }
                    if (entry.Command.Kind != LyLinkBusKind.Scan && entry.Rx.Length > 0)
                    {
                        if (await Dialog("操作详情", body, "作为对比基准")) { state.Baseline = entry; Render(); }
                    }
                    else await Dialog("操作详情", body);
                }
                var button = Allow(Btn("", Details, "", "flat", "查看操作详情 · " + entry.Command.Label), BusIdle);
                button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.Content = BusFields((tight ? 1.15 : .91, Mono($"{entry.Time:HH:mm:ss.fff}", 12, Muted)),
                    (.72, T(entry.Source, 12)), (2, T(entry.Command.Label, 12, true)),
                    (1.38, Mono(entry.Rx.Length > 0 ? entry.RxHex : entry.Command.TxHex, 12)),
                    (1.1, T(entry.Status, 12, false, entry.Error.Length > 0 ? Red : Green)));
                list.Children.Add(button);
            }
        }
        card.Children.Add(Rule());
        card.Children.Add(list);
        card.Children.Add(Between(label, H(5, Btn("", () => { if (state.Offset > 0) { state.Offset -= rows; Show(); } },
                "\uE76B", "flat", "上一页"), Btn("", () =>
                { if (state.Offset + rows < state.History.Count) { state.Offset += rows; Show(); } }, "\uE76C", "flat", "下一页"))));
        Show();
        return Panel(card, 13);
    }
}
