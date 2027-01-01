using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement ScopePage()
    {
        scopeRepaint = null;
        bool frozen = scopeFrozen != null, live = scopeRunning && !frozen;
        bool data = scope?.Count > 0;
        var source = Select("示波器数据源", ["当前串口 RX", "UART / RTT 旁路", "三通道示例"], scopeSource, i =>
        {
            if (!scopeRunning) scopeSource = i;
            Render();
        }, 166);
        source.IsEnabled = !scopeRunning;
        var controls = H(7, source, Btn("触发与坐标", ScopeSettings, "\uE713"),
            Allow(Btn(frozen ? "跟随" : "冻结", FreezeScope, frozen ? "\uE768" : "\uE769"), scopeRunning && data),
            scopeRunning ? Btn("停止", () => StopScope("采集已停止，记录已保留。"), "\uE71A", "red")
                : Btn("开始采集", StartScope, "\uE768", "blue"));
        var title = H(8, I("\uE9D9", 19, Blue), T("串口示波器", 17, true));
        if (!narrow) title.Children.Add(Badge(frozen ? "显示冻结" : live ? "采集中" : data ? "已停止" : "待采集",
            live ? Green : Blue, Bg, true));
        string trigger = scopeEdge == LyLinkScopeEdge.Continuous ? "连续采集" :
            $"CH{scopeChannel + 1} {(scopeEdge == LyLinkScopeEdge.Rising ? "上升沿" : "下降沿")}  {scopeLevel:G6}";
        var notes = V(8, narrow ? V(8, title, Left(controls)) : Between(title, controls));
        notes.Children.Add(Wrap($"{trigger}    ·    {(scopeFixed ? $"量程 {scopeMin:G5} ～ {scopeMax:G5}" : "自动量程")}" +
            (scopeOrigin.Length > 0 ? $"    ·    本次记录  {scopeOrigin}" : ""), 13));
        if (scopeNote.Length > 0) notes.Children.Add(Wrap(scopeNote, 13, Blue));
        var content = V(10, Panel(notes, 13));
        if (!data || scope == null)
        {
            var state = Wrap("", 13, Gold);
            var intro = V(12, Center(I("\uE9D9", 33, Blue)),
                Center(T(live ? "等待完整的数字行" : "每行一组采样，可同时查看 8 路", 18, true)),
                Center(Wrap(scopeSource switch
                {
                    0 => "先在本窗口的串口终端连接设备。只读取新收到的数据，不重复打开串口。",
                    1 => "请先连接本地 LY-Link 并在「UART / RTT」开启旁路监听。示波器跟随当前通道。",
                    _ => "用正弦、方波与叠加波试用触发、冻结和游标读数。示例不访问硬件。"
                }, 14, Ink)), Center(state));
            if (!live && scopeSource == 1)
                intro.Children.Add(Center(Link("前往 UART / RTT", () => { page = 3; Render(); })));
            else if (!live && scopeSource != 2)
                intro.Children.Add(Center(Link("运行三通道示例", () => { scopeSource = 2; StartScope(); })));
            content.Children.Add(Panel(intro, tall ? 40 : 24));
            var examples = Cols((1, V(6, Small("逗号或空格分隔"), Mono("1.25,0.8,-3.1", 14, Ink))),
                (1, V(6, Small("固定名称与顺序"), Mono("A=1.25,B=0.8,C=-3.1", 14, Ink))));
            content.Children.Add(Panel(V(9, T("数据格式", 15, true), examples,
                Wrap("第一条完整数据确定通道数和格式。使用换行符结束每行，名称以英文字母开头。", 13)), 14));
            void Waiting()
            {
                if (scope?.Count > 0) { Render(); return; }
                state.Text = scope?.InvalidLines > 0 ? $"已跳过 {scope.InvalidLines:N0} 行。请核对数据格式及波特率。" : "";
            }
            scopeRepaint = Waiting;
            Waiting();
            return content;
        }

        var capture = scope;
        int channels = capture.Names.Count;
        int available = scopeFrozen?.Length ?? capture.Count;
        int maxOffset = Math.Max(0, available - ScopeDepth);
        scopeOffset = Math.Clamp(scopeOffset, 0, maxOffset);
        var window = Select("可视采样点数", scopeDepths.Select(d => $"{d:N0} 点").ToArray(), scopeWidth,
            i => { scopeWidth = i; Render(); }, 130);
        window.IsEnabled = !scopeRunning || scopeEdge == LyLinkScopeEdge.Continuous;
        var export = Btn("导出 CSV", ExportScope, "\uE74E", "link");
        ToolTipService.SetToolTip(export, "导出所保留的全部采样点和通道，显示冻结时导出冻结快照");
        var headline = T("", 13, true);
        var graph = new LyLinkScopePlot { Height = tall ? 314 : 239 };
        AutomationProperties.SetName(graph, "串口波形，移动指针查看各通道采样值");
        var notesLine = Wrap("", 12);
        var plotArea = V(6, Between(headline, H(6, window, export, Allow(Btn("清空", ClearScope, "\uE74D", "link"), !scopeRunning))),
            graph, notesLine);
        var values = new TextBlock[channels, 6];
        var stats = V(5);
        Grid Row(FrameworkElement label, FrameworkElement[] fields) => Cols((1.35, label), (1, fields[0]), (1, fields[1]),
            (1, fields[2]), (1, fields[3]), (1, fields[4]), (1, fields[5]));
        stats.Children.Add(Row(Small("可见通道"), [Small("末值"), Small("最小值"), Small("最大值"),
            Small("峰峰值"), Small("均值"), Small("有效值")]));
        stats.Children.Add(Rule());
        for (int i = 0; i < channels; i++)
        {
            int ch = i;
            string color = LyLinkWatchPlot.ColorHex(i, dark);
            var name = T(capture.Names[i], 13, true, color);
            var toggle = new CheckBox { Content = name, MinWidth = 0, MinHeight = 28, IsChecked = (scopeMask & 1 << i) != 0 };
            AutomationProperties.SetName(toggle, $"显示 CH{i + 1} {capture.Names[i]}");
            ToolTipService.SetToolTip(toggle, $"CH{i + 1}  ·  {capture.Names[i]}");
            toggle.Click += (_, _) =>
            {
                int next = scopeMask ^ 1 << ch;
                if ((next & ((1 << channels) - 1)) == 0) { toggle.IsChecked = true; return; }
                scopeMask = next;
                Render();
            };
            var fields = new FrameworkElement[6];
            for (int c = 0; c < fields.Length; c++)
                fields[c] = values[i, c] = Mono("—", 13, (scopeMask & 1 << i) == 0 ? Muted : c == 0 ? color : Ink);
            stats.Children.Add(Row(toggle, fields));
        }
        long previous = -1;
        int lastOffset = -1;
        void Paint()
        {
            string step = capture.Complete ? "触发完成" : frozen ? "显示冻结，仍在采集" :
                live ? capture.TriggerIndex != null ? "触发后采集" : scopeEdge == LyLinkScopeEdge.Continuous ? "实时" : "等待触发" : "已停止";
            notesLine.Text = $"{step}    ·    收到 {capture.Total:N0} 点    ·    跳过 {capture.InvalidLines:N0} 行" +
                (capture.MissedBlocks > 0 ? $"    ·    缺失 {capture.MissedBlocks:N0} 个日志块" : "") +
                (capture.DroppedBytes > 0 ? $"    ·    旁路丢失 {capture.DroppedBytes:N0} B" : "") +
                (capture.Total > LyLinkScope.Capacity ? $"    ·    保留最近 {LyLinkScope.Capacity:N0} 点" : "");
            long position = scopeFrozen?[^1].Index ?? capture.Total - 1;
            if (previous == position && lastOffset == scopeOffset) return;
            previous = position;
            lastOffset = scopeOffset;
            int end = (scopeFrozen?.Length ?? capture.Count) - scopeOffset;
            var rows = scopeFrozen == null ? capture.Window(ScopeDepth, scopeOffset) : scopeFrozen[Math.Max(0, end - ScopeDepth)..end];
            headline.Text = $"#{rows[0].Index:N0} – #{rows[^1].Index:N0}    ·    {rows.Length:N0} 点";
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            for (int ch = 0; ch < channels; ch++)
            {
                var measure = LyLinkScope.Measure(rows, ch);
                if ((scopeMask & 1 << ch) != 0)
                {
                    low = Math.Min(low, measure.Minimum);
                    high = Math.Max(high, measure.Maximum);
                }
                double[] cells = [rows[^1].Values[ch], measure.Minimum, measure.Maximum, measure.Span, measure.Average, measure.Rms];
                for (int c = 0; c < cells.Length; c++)
                    values[ch, c].Text = cells[c].ToString("G5", CultureInfo.InvariantCulture);
            }
            double pad = low == high ? Math.Max(1e-9, Math.Abs(low) * .12) : (high - low) * .08;
            double? level = capture.Trigger.Edge != LyLinkScopeEdge.Continuous ? capture.Trigger.Level : null;
            graph.Update(rows, capture.Names, scopeMask, ScopeRate, dark,
                scopeFixed ? scopeMin : low - pad, scopeFixed ? scopeMax : high + pad, capture.TriggerIndex, level);
        }
        if (!live && maxOffset > 0)
        {
            var move = new Slider { Minimum = 0, Maximum = maxOffset, Value = maxOffset - scopeOffset,
                StepFrequency = 1, IsThumbToolTipEnabled = false };
            AutomationProperties.SetName(move, "移动采样窗口");
            move.ValueChanged += (_, e) =>
            {
                scopeOffset = Math.Clamp(maxOffset - (int)e.NewValue, 0, maxOffset);
                Paint();
            };
            plotArea.Children.Add(Cols((-1, Small("较早")), (1, Anchor(move, 10, 0, 10)), (-1, Small("最新"))));
        }
        scopeRepaint = Paint;
        Paint();
        content.Children.Add(Panel(plotArea, 13));
        content.Children.Add(Panel(stats, 13));
        return content;
    }
}
