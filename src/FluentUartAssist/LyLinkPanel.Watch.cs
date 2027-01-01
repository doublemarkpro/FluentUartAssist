using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement WatchPage()
    {
        var import = Allow(Btn("导入 ELF", ImportElf, "\uE8E5"), !Tracing && !busy);
        var demo = Allow(Btn(imageFile == null ? "运行示例" : "模拟追踪", () => BeginTrace(true), "\uE768", "link"),
            !Tracing && !busy && (imageFile == null || watches.Count > 0));
        var run = Tracing ? Btn("停止追踪", () => StopTrace("用户已停止追踪"), "\uE71A") :
            Allow(Btn("开始追踪", () => BeginTrace(false), "\uE768", "blue"), online && !busy && imageFile != null && watches.Count != 0);
        var rate = Select("采样间隔", Periods.Select(ms => ms + " ms").ToArray(), Array.IndexOf(Periods, period),
            i => period = Periods[i], 110);
        rate.IsEnabled = !Tracing;
        var actions = H(7, rate, import);
        if (!Tracing) actions.Children.Add(demo);
        actions.Children.Add(run);
        string filename = imageFile == null ? (watches.Count == 0 ? "尚未导入文件" : "内置示例 · 不使用目标板") :
            $"{imageName}  ·  {imageFile.Symbols.Length:N0} 个符号";
        var source = simulation ? Badge("模拟数据", Gold, dark ? "493C24" : "FFF2D6", true) :
            HardwareBusy ? Live("SWD") : Badge(online ? "已连接探针" : "离线", Muted, Bg, true);
        var label = Middle(V(5, H(10, T("变量追踪", 17, true), source), T(filename, 13, false, Muted)));
        var top = Panel(tight ? V(9, label, Left(actions)) : Between(label, actions), 14);
        var note = Wrap("", 13, Muted);
        var elapsed = Small("");
        var add = Allow(Btn("添加变量", ChooseWatch, "\uE710", "link"), !Tracing && !busy && imageFile != null && watches.Count < 8);
        var rows = V(8, Between(H(10, T("监控变量", 16, true), Small($"{watches.Count} / 8")), add));
        if (watches.Count == 0)
        {
            var empty = V(13, Center(I("\uE9D9", 34, Blue)), Center(T(imageFile == null ? "从 ELF 选择要观察的变量" : "选择第一个变量", 19, true)),
                Center(Wrap(imageFile == null ? "支持 32 位小端 ARM ELF / AXF 中的全局变量和静态变量。" :
                    "按名称或地址搜索。文件缺少类型信息时，可手动指定相同宽度的数据类型。", 14)),
                Center(imageFile == null ? Btn("选择 ELF / AXF", ImportElf, "\uE8E5", "blue") : Btn("选择变量", ChooseWatch, "\uE710", "blue")));
            return Rows((-1, top), (1, Anchor(Panel(Center(empty), 24), 0, 12, 0, 12)),
                (-1, Panel(Wrap("运行示例只生成模拟数据。读取实机时请使用与板上程序匹配的 ELF，程序会先核对调试接口、目标身份和 Flash 加载段。", 13), 14)));
        }

        for (int i = 0; i < watches.Count; i++)
        {
            int channel = i;
            var item = watches[i];
            var symbol = item.Symbol;
            string color = LyLinkWatchPlot.ColorHex(i, dark);
            var value = Mono("—", 16, color);
            value.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var hex = Mono("—", 13, Muted);
            var remove = Allow(Btn("", () => RemoveWatch(channel), "\uE711", "flat", "移除变量 " + symbol.Name), !Tracing);
            var displayName = T(symbol.Name, 14, true);
            ToolTipService.SetToolTip(displayName, $"{symbol.Name}  ·  {symbol.Section}  ·  {symbol.Size} B");
            var row = Cols((-1, Anchor(Dot(color, 9), 2, 0, 10)), (1.55, displayName),
                (1, Mono($"0x{symbol.Address:X8}", 13, Muted)), (.82, Mono(item.Type.ToString(), 13, Muted)),
                (1.58, value), (tight ? -1 : 1.36, tight ? new Grid() : hex), (-1, remove));
            rows.Children.Add(Rule());
            rows.Children.Add(row);
            refresh.Add(() =>
            {
                if (latest[channel] is not { } point) return;
                value.Text = point.Text;
                hex.Text = point.Hex;
                ToolTipService.SetToolTip(value, $"{point.Text}  ·  {point.Hex}  ·  {point.Seconds:0.000000} s");
            });
        }
        var graph = new LyLinkWatchPlot { MinHeight = independent ? Math.Max(193, watches.Count * 70) : 190 };
        var modes = Segments(["分轨", "叠加"], independent ? 0 : 1, i => { independent = i == 0; Render(); });
        var window = Select("变量时间窗口", Spans.Select(n => n + " 秒").ToArray(), Array.IndexOf(Spans, span),
            i => { span = Spans[i]; Render(); }, 95);
        var hold = Btn(series.Paused ? "继续" : "冻结", () =>
        {
            series.Pause(!series.Paused);
            Drain();
            Render();
        }, series.Paused ? "\uE768" : "\uE769", "flat");
        var export = Btn("导出 CSV", ExportTrace, "\uE74E");
        var toolbar = Between(H(12, T("变量波形", 16, true), modes), H(6, window, hold, export));
        var area = Rows((-1, toolbar), (1, Anchor(graph, 0, 9, 0, 6)), (-1, Between(note, elapsed)));
        refresh.Add(() =>
        {
            graph.Update(series.Points, span, independent, dark);
            export.IsEnabled = series.Points.Count != 0;
            hold.IsEnabled = Tracing && series.Points.Count != 0 || series.Paused;
            string rateText = samples > 1 && lastTime > firstTime ? $"{(samples - 1) / (lastTime - firstTime):0.0} Hz" : "—";
            elapsed.Text = $"   {rateText}  ·  {samples:N0} 批";
            note.Text = series.Paused ? "曲线和数值已冻结" + (Tracing ? " · 仍在采样" : "") :
                traceNote.Length > 0 ? traceNote : online ? "实机追踪将核对板上程序。" : "离线 · 可使用模拟追踪";
        });
        return Rows((-1, top), (-1, Anchor(Panel(rows, 13), 0, 12, 0, 12)), (1, Panel(area, 14)));
    }
}
