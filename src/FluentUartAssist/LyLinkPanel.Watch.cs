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
            Allow(Btn("开始追踪", () => BeginTrace(false), "\uE768", "blue"), online && !busy && (imageFile != null || ManualReady) && watches.Count != 0);
        var rate = Select("采样间隔", Periods.Select(ms => ms + " ms").ToArray(), Array.IndexOf(Periods, period),
            i => period = Periods[i], 110);
        rate.IsEnabled = !Tracing;
        var actions = H(7, rate, import);
        if (!Tracing) actions.Children.Add(demo);
        actions.Children.Add(run);
        string filename = imageFile == null && manualTarget != null ? (ManualReady ? "手动地址 · 只读" : "请重新核对地址") : imageFile == null ? (watches.Count == 0 ? "尚未导入文件" : "内置示例 · 不使用目标板") :
            $"{imageName}  ·  {imageFile.Symbols.Length:N0} 个可追踪标量";
        var source = simulation ? Badge("模拟数据", Gold, dark ? "493C24" : "FFF2D6", true) :
            HardwareBusy ? Live("SWD") : Badge(online ? "已连接调试器" : "离线", Muted, Bg, true);
        var label = Middle(V(5, H(10, T("变量追踪", 17, true), source), T(filename, 13, false, Muted)));
        var top = Panel(V(6, tight ? V(9, label, Left(actions)) : Between(label, actions),
            H(5, Allow(Link("手动地址", AddKnownAddress), !Tracing && !busy),
                Allow(Link("保存列表", () => WatchFile(true)), !Tracing && !busy && imageFile != null && watches.Count > 0),
                Allow(Link("打开列表", () => WatchFile(false)), !Tracing && !busy && imageFile != null),
                Link("实验对比", () => Experiments(false)))), 12);
        var note = Wrap("", 13, Muted);
        var elapsed = Small("");
        var add = Allow(Btn("添加变量", ChooseWatch, "\uE710", "link"), !Tracing && !busy && imageFile != null && watches.Count < 8);
        if (watches.Count == 0)
        {
            var empty = V(13, Center(I("\uE9D9", 34, Blue)), Center(T(imageFile == null ? "从 ELF 选择要观察的变量" : "选择第一个变量", 19, true)),
                Center(Wrap(imageFile == null ? "支持 32 位小端 ARM ELF / AXF 中的全局变量和静态变量。" :
                    "可展开结构体与数组，或按成员名、地址、类型和节名搜索。缺少类型时可选择同宽类型。", 14)),
                Center(imageFile == null ? Btn("选择 ELF / AXF", ImportElf, "\uE8E5", "blue") : Btn("选择变量", ChooseWatch, "\uE710", "blue")));
            return Rows((-1, top), (1, Anchor(Panel(Center(empty), 24), 0, 12, 0, 12)),
                (-1, Panel(Wrap("运行示例只生成模拟数据。读取实机时请使用与板上程序匹配的 ELF，程序会先核对调试接口、目标身份和 Flash 加载段。", 13), 14)));
        }

        ReadTraceEnd();
        var format = Select("读数格式", ["数值", "十六进制", "二进制", "科学计数", "原始字节"], (int)watchFormat,
            i => { watchFormat = (LyLinkWatchFormat)i; Render(); }, 122);
        var rows = V(6);
        var restore = Btn("全部显示", () => { hiddenWatches = 0; Render(); }, "", "link");
        restore.Visibility = hiddenWatches == 0 ? Visibility.Collapsed : Visibility.Visible;
        rows.Children.Add(Between(H(8, T("监控变量", 16, true), Badge($"{watches.Count} / 8")),
            H(6, restore, format, add)));
        Grid Row(FrameworkElement eye, FrameworkElement name, FrameworkElement address, FrameworkElement type,
            FrameworkElement value, FrameworkElement remove) => Cols(
            (-1, Sized(eye, 36)), (1.15, Anchor(name, 4, 0, 6)), (-1, Sized(address, 100)),
            (-1, Sized(type, 90)), (1.55, Anchor(value, 8, 0, 4)), (-1, Sized(remove, 34)));
        rows.Children.Add(Row(new Grid(), Small("变量 / 成员"), Small("地址"), Small("类型"), Small("窗口末值"), new Grid()));

        for (int i = 0; i < watches.Count; i++)
        {
            int channel = i;
            var item = watches[i];
            var symbol = item.Symbol;
            string color = LyLinkWatchPlot.ColorHex(i, dark);
            var value = Mono("—", 15, color);
            value.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            value.IsTextSelectionEnabled = true;
            value.TextWrapping = TextWrapping.Wrap;
            value.TextTrimming = TextTrimming.None;
            bool hidden = (hiddenWatches & (1 << i)) != 0;
            var eye = Btn("", () => { hiddenWatches ^= 1 << channel; Render(); }, "", "flat",
                (hidden ? "显示曲线 " : "隐藏曲线 ") + symbol.Name);
            eye.Content = I(hidden ? "\uED1A" : "\uE890", 16, hidden ? Muted : color);
            eye.IsEnabled = hidden || System.Numerics.BitOperations.PopCount((uint)hiddenWatches) < watches.Count - 1;
            var remove = Allow(Btn("", () => RemoveWatch(channel), "\uE711", "flat", "移除变量 " + symbol.Name), !Tracing && !busy);
            var displayName = T(symbol.Name, 14, true, hidden ? Muted : Ink);
            ToolTipService.SetToolTip(displayName, $"{symbol.Name}  ·  {symbol.Section}  ·  {symbol.Size} B");
            var types = LyLinkWatchVariable.Types(symbol.Size);
            var type = Select("类型 " + symbol.Name, types.Select(t => t.ToString()).ToArray(), Array.IndexOf(types, item.Type),
                index => ChangeWatchType(channel, types[index]));
            type.IsEnabled = !Tracing && !busy && imageFile != null;
            rows.Children.Add(Rule());
            rows.Children.Add(Row(eye, displayName, Mono($"0x{symbol.Address:X8}", 13, Muted), type, value, remove));
            refresh.Add(() =>
            {
                if (latest[channel] is not { } point)
                {
                    value.Text = "—";
                    ToolTipService.SetToolTip(value, null);
                    return;
                }
                value.Text = point.Format(watchFormat);
                ToolTipService.SetToolTip(value, $"{point.Text}  ·  {point.Hex}  ·  {point.Seconds:0.000000} s");
            });
        }
        int shown = watches.Count - System.Numerics.BitOperations.PopCount((uint)hiddenWatches);
        var graph = new LyLinkWatchPlot { MinHeight = independent ? Math.Max(193, shown * 70) : 190 };
        var modes = Segments(["分轨", "叠加"], independent ? 0 : 1, i => { independent = i == 0; Render(); });
        var window = Select("变量时间窗口", Spans.Select(n => n + " 秒").ToArray(), Array.IndexOf(Spans, span),
            i =>
            {
                if (traceStart.HasValue)
                    traceStart = LyLinkSeries.WindowStart(series.Points, Spans[i], traceStart + (span - Spans[i]) * .5);
                span = Spans[i];
                Render();
            }, 92);
        var hold = Btn(series.Paused ? "继续" : "冻结", () =>
        {
            series.Pause(!series.Paused);
            traceStart = null;
            Drain();
            Render();
        }, series.Paused ? "\uE768" : "\uE769", "flat");
        var export = Btn("导出 CSV", ExportTrace, "\uE74E");
        ToolTipService.SetToolTip(export, "导出当前时间窗口内全部监控变量，包含隐藏的通道");
        var modesPanel = H(10, T("变量波形", 16, true), modes);
        var controls = H(6, window, hold, export);
        FrameworkElement toolbar = tight ? V(6, modesPanel, Left(controls)) : Between(modesPanel, controls);
        var position = Mono("", 12, Muted);
        var browse = V(3);
        if ((!Tracing || series.Paused) && series.Points.Count > 0)
        {
            double min = LyLinkSeries.WindowStart(series.Points, span, 0);
            double max = LyLinkSeries.WindowStart(series.Points, span);
            if (max > min)
            {
                var slider = new Slider
                {
                    Maximum = max, Minimum = min, StepFrequency = .001,
                    Value = LyLinkSeries.WindowStart(series.Points, span, traceStart),
                    IsThumbToolTipEnabled = false
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, "浏览历史波形");
                slider.ValueChanged += (_, e) =>
                {
                    if (!slider.IsLoaded || disposed || Tracing && !series.Paused) return;
                    traceStart = e.NewValue >= max - .0005 ? null : e.NewValue;
                    ReadTraceEnd();
                    foreach (var update in refresh) update();
                };
                browse.Children.Add(Cols((-1, Anchor(Small("回看"), 0, 0, 10)), (1, slider),
                    (-1, Anchor(position, 9)), (-1, Link("回到末尾", () => { traceStart = null; Render(); }))));
            }
        }
        var area = Rows((-1, toolbar), (1, Anchor(graph, 0, 9, 0, 4)), (-1, browse), (-1, Between(note, elapsed)));
        double? lastStart = null;
        int lastSamples = -1;
        refresh.Add(() =>
        {
            if (lastSamples != samples && !series.Paused || lastSamples < 0 || lastStart != traceStart)
            {
                graph.Update(series.Points, span, independent, dark, traceStart, hiddenWatches, watchFormat);
                double from = LyLinkSeries.WindowStart(series.Points, span, traceStart);
                position.Text = $"{from:0.###} – {from + span:0.###} s";
                lastSamples = samples;
                lastStart = traceStart;
            }
            export.IsEnabled = series.Points.Count != 0 && latest.Any(p => p != null);
            hold.IsEnabled = Tracing && series.Points.Count != 0 || series.Paused;
            string rateText = samples > 1 && lastTime > firstTime ? $"{(samples - 1) / (lastTime - firstTime):0.0} Hz" : "—";
            elapsed.Text = $"   {rateText}  ·  {samples:N0} 批";
            note.Text = series.Paused ? "曲线和数值已冻结" + (Tracing ? " · 仍在采样" : "") :
                traceNote.Length > 0 ? traceNote : ManualReady ? "仅按地址读取，不校验固件。" : online ? "实机追踪将核对板上程序。" : "离线 · 可使用模拟追踪";
        });
        return Rows((-1, top), (-1, Anchor(Panel(rows, 13), 0, 12, 0, 12)), (1, Panel(area, 14)));
    }

    private async void ChangeWatchType(int index, ValueTypeCode type)
    {
        if (Tracing || busy || modal || disposed || index >= watches.Count) return;
        var item = watches[index];
        if (!LyLinkWatchVariable.Types(item.Symbol.Size).Contains(type) || type == item.Type) return;
        if (samples > 0 && !await ReplaceSamples()) { Render(); return; }
        if (disposed || Tracing || busy || index >= watches.Count || watches[index] != item) return;
        ResetSeries();
        watches[index] = item with { Type = type };
        Render();
    }
}
