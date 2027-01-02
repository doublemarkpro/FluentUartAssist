using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement LogicPage()
    {
        var acquisition = Select("采集模式", LogicAcquisitions, logicAcquisition,
            i => { logicAcquisition = i; Render(); }, 118);
        acquisition.IsEnabled = LogicIdle;
        var run = Allow(Btn("开始", StartLogic, "\uE768", "blue"), LogicIdle && LogicBlocker() == "");
        var setup = Allow(Btn("采集设置", EditLogicSettings, "\uE713"), LogicIdle);
        var example = Allow(Btn("载入示例", ShowLogicExample, "", online ? "" : "blue"), LogicIdle);
        var open = Allow(Btn("打开", OpenLogic, "\uE8E5", "", "打开四通道 DSL 波形"), LogicIdle);
        var save = Allow(Btn("导出", () => { }, "\uE74E"), LogicIdle && LogicHasData);
        var menu = new MenuFlyout();
        void ExportItem(string label, LyLinkLogicExport format)
        {
            var item = new MenuFlyoutItem { Text = label, IsEnabled = format is not (LyLinkLogicExport.Frames or LyLinkLogicExport.Json) || logicMatches.Length != 0 };
            if (format is LyLinkLogicExport.Frames or LyLinkLogicExport.Json)
                menu.Opening += (_, _) =>
                {
                    item.Text = $"筛选帧  ·  {(format == LyLinkLogicExport.Json ? "JSON" : "CSV")}  ({logicMatches.Length:N0})";
                    item.IsEnabled = logicMatches.Length != 0;
                };
            item.Click += (_, _) => SaveLogic(format);
            menu.Items.Add(item);
        }
        ExportItem("保存波形  ·  DSL", LyLinkLogicExport.Dsl);
        ExportItem("仿真波形  ·  VCD", LyLinkLogicExport.Vcd);
        ExportItem("全部样点  ·  CSV", LyLinkLogicExport.Samples);
        ExportItem($"筛选帧  ·  CSV  ({logicMatches.Length:N0})", LyLinkLogicExport.Frames);
        ExportItem("筛选帧  ·  JSON", LyLinkLogicExport.Json);
        save.Flyout = menu;

        var protocol = Select("总线协议", LogicModes, (int)LogicMode,
            i => RecodeLogic(LyLinkLogic.DefaultPlan((LogicKind)i)), 138);
        protocol.IsEnabled = LogicIdle;
        var capture = H(7, setup, acquisition, run);
        var files = H(7, protocol, example, open, save);
        var settings = logicAcquisition == 2 ?
            $"实时流式   ·   {LyLinkLogicPlot.Hz(logicSettings.Rate)}   ·   保留最近 {logicSettings.Depth:N0} 点，不使用触发条件" :
            "下次采集   " + LogicSummary(logicSettings);
        var advanced = Allow(Btn("高级触发", () => EditLogicPattern(false), "", "link"), LogicIdle && logicAcquisition != 2);
        var bar = V(8, narrow ? V(7, capture, files) : Between(capture, files), Between(Wrap(settings, 13), advanced));
        if (LogicRunning)
        {
            var progress = new ProgressBar { Maximum = 100, Height = 5 };
            var label = T("", 13, true, Blue);
            refresh.Add(() =>
            {
                var p = logicProgress;
                label.Text = p.Phase + (p.Percent > 0 ? $"  ·  {p.Percent}%" : "") +
                    (p.Pins is byte pins ? $"  ·  CH3…0  {Convert.ToString(pins & 15, 2).PadLeft(4, '0')}" : "");
                progress.IsIndeterminate = p.Percent == 0;
                progress.Value = p.Percent;
            });
            bar.Children.Add(Between(V(4, label, progress), Anchor(Btn(logicLive ? "停止并保留" : "取消任务", CancelLogic, "", "red"), 14)));
        }
        else if (logicNote.Length != 0) bar.Children.Add(Wrap(logicNote, 13, error.Length > 0 ? Gold : Green));
        else if (LogicBlocker() is { Length: > 0 } why && (online || !LogicHasData)) bar.Children.Add(Wrap(why, 13));
        var content = V(10, Panel(bar, 13));
        if (logicLive)
        {
            var detail = Wrap(logicSummary, 14, Ink);
            var preview = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            LyLinkLogicSlice? displayed = null;
            void Show()
            {
                detail.Text = logicSummary;
                if (logicPreview is not { } latest || latest == displayed) return;
                displayed = latest;
                var previewPlot = new LyLinkLogicPlot(latest.Wave, dark)
                    { Height = tall ? 290 : 224, IsHitTestVisible = false };
                previewPlot.Update(new(0, latest.Wave.Count), 0, latest.Wave.Count - 1, 0);
                preview.Content = previewPlot;
            }
            refresh.Add(Show);
            Show();
            content.Children.Add(Panel(V(10, detail, preview, Wrap("实时预览仅显示当前片段。停止后可测量、查找、解码或导出。", 13)), 14));
            return content;
        }
        if (logicWave is not { } wave || logicReport is not { } report)
        {
            var pins = H(16);
            for (int i = 0; i < 4; i++) pins.Children.Add(H(6, Dot(LyLinkWatchPlot.ColorHex(i, dark)), T(LogicPinLabel(i), 13, true)));
            content.Children.Add(Panel(V(13, Center(I("\uE9D9", 30, Blue)), Center(T("四通道逻辑分析仪", 19, true)),
                Center(pins), Center(Wrap("选择 UART、SPI、I²C 或 Modbus RTU 并载入示例，或打开已保存的 DSL。", 14)),
                Center(Allow(Btn("解码设置", EditLogicDecoder, "\uE9E9"), LogicIdle))), 32));
            return content;
        }

        var summary = H(9, Badge(LyLinkLogicPlot.Hz(wave.Rate)), T($"{wave.Count:N0} 点", 13, true),
            Small(LogicPulse.Duration(wave.Count, wave.Rate)));
        var source = T(logicSource + (logicDirty ? "   ·   未保存" : ""), 13, true, logicDirty ? Gold : Muted);
        ToolTipService.SetToolTip(source, source.Text);
        var plot = new LyLinkLogicPlot(wave, dark) { Height = tall ? 330 : 286 };
        plot.SetFrames(logicMatches);
        var readout = Wrap("", 13, Ink);
        var position = Small("");
        void Move(LogicViewport view) => plot.Update(view, logicA, logicB, logicActive);
        var choose = Select("下次放置的游标", ["游标 A", "游标 B"], logicActive, i => logicActive = i, 105);
        var lane = Select("跳变定位通道", ["CH0", "CH1", "CH2", "CH3"], logicPin, i => logicPin = i, 84);
        void Edge(bool forward)
        {
            long from = logicActive == 0 ? logicA : logicB;
            if (wave.Channel(logicPin).AdjacentEdge(from, forward) is not long edge)
            {
                position.Text = $"CH{logicPin} 此方向没有更多跳变。";
                return;
            }
            var view = edge < logicView.Left || edge >= logicView.Right ?
                LogicViewport.Fit(wave.Count, edge, logicView.Width) : logicView;
            plot.Update(view, logicActive == 0 ? edge : logicA, logicActive == 1 ? edge : logicB, logicActive);
        }
        var move = H(5, lane, Btn("", () => Edge(false), "\uE76B", "", "当前游标移至上一个边沿"),
            Btn("", () => Edge(true), "\uE76C", "", "当前游标移至下一个边沿"), choose);
        var zoom = H(5, Btn("", () => Move(logicView.Zoom(wave.Count, .5, 240)), "\uE8A3", "", "放大波形"),
            Btn("", () => Move(logicView.Zoom(wave.Count, .5, -240)), "\uE71F", "", "缩小波形"),
            Btn("全览", () => Move(new(0, wave.Count))),
            Btn("A–B", () => Move(LogicViewport.Fit(wave.Count, (logicA + logicB) / 2d, Math.Abs(logicB - logicA) * 1.15))),
            Allow(Btn("触发点", () => Move(LogicViewport.Fit(wave.Count, wave.TriggerSample ?? 0, logicView.Width))),
                wave.TriggerSample != null));
        plot.Changed = (view, first, second, active) =>
        {
            logicView = view;
            logicA = first;
            logicB = second;
            logicActive = choose.SelectedIndex = active;
            long diff = Math.Abs(second - first);
            string Time(long t) => LogicPulse.Duration(t, wave.Rate);
            readout.Text = $"A  {Time(first)}     B  {Time(second)}     Δt  {Time(diff)}     " +
                (diff == 0 ? "游标重合" : $"1/Δt  {LyLinkLogicPlot.Hz(wave.Rate / (double)diff)}");
            position.Text = $"样点 {view.Left:N0} – {view.Right - 1:N0}  ·  {Time(view.Width)}" +
                (wave.TriggerSample is long t ? $"  ·  T {Time(t)}" : "");
        };
        Move(logicView);
        var stats = Wrap(string.Join("    ·    ", wave.Channels.Select(c => $"CH{c.Id}  {c.Edges.Length:N0} 次跳变")), 12);
        var finds = H(5, Allow(Btn("查找脉冲", () => EditLogicPattern(true)), LogicIdle),
            Allow(Link("下一处", NextLogicPattern), LogicIdle && logicFindFrom > 0));
        content.Children.Add(Panel(V(7, Between(source, summary), Rule(), plot, readout,
            narrow ? V(6, zoom, move) : Between(zoom, move), position, Between(stats, finds),
            Wrap("滚轮缩放，拖动平移，单击交替放置 A / B。点击边沿附近将吸附。左侧为全段高电平占比与平均频率。", 12)), 13));
        content.Children.Add(LogicFrames(wave, report, plot));
        return content;
    }

    private FrameworkElement LogicFrames(LogicCapture wave, LogicReport report, LyLinkLogicPlot plot)
    {
        var note = Wrap(string.Join("    /    ", report.Plan.Buses.Select(b => b.Label)), 13, Blue);
        var edits = H(4, Allow(Btn("多协议", EditLogicLayers), LogicIdle));
        var kinds = report.Plan.Buses.Select(b => b.Kind).Distinct().ToArray();
        foreach (var kind in kinds)
            edits.Children.Add(Allow(Btn(kinds.Length == 1 ? "解码设置" : LogicModes[(int)kind],
                () => EditLogicDecoder(kind), kinds.Length == 1 ? "\uE713" : "", "flat"), LogicIdle));
        var body = V(8, Between(H(10, T("协议帧", 16, true), Badge($"{report.Frames.Length:N0} 帧")),
            edits), note);
        if (report.TrialNotice.Length != 0) body.Children.Add(Wrap(report.TrialNotice + "建议提高采样率。", 13, Gold));
        if (report.EmptyReason is string empty)
        {
            body.Children.Add(Wrap(empty, 13, report.Failure == null ? Muted : Gold));
            return Panel(body, 13);
        }
        var query = new TextBox
        {
            PlaceholderText = "文本、HEX、ch:2 或 type:RTU", Text = logicDraft, MaxLength = 128, IsEnabled = LogicIdle,
            FontSize = 13
        };
        var buses = report.Frames.Select(f => f.Bus).Distinct().ToArray();
        var visibleBuses = new HashSet<string>(buses.Where(b => !logicHiddenBuses.Contains(b)));
        var busToggles = H(5);
        var errors = new CheckBox { Content = "仅异常", IsChecked = logicErrors, IsEnabled = LogicIdle };
        var rows = V(2);
        var exportFrames = Allow(Btn("导出帧", () => SaveLogic(LyLinkLogicExport.Frames)), LogicIdle);
        var count = Small("");
        var detail = V(5);
        void ShowRows()
        {
            exportFrames.IsEnabled = LogicIdle && logicMatches.Length != 0;
            rows.Children.Clear();
            detail.Children.Clear();
            int pageCount = Math.Max(1, (logicMatches.Length + LogicRows - 1) / LogicRows);
            count.Text = $"{logicMatches.Length:N0} 帧    ·    {logicRow + 1} / {pageCount}";
            if (logicMatches.Length == 0) { rows.Children.Add(Wrap("没有匹配项，试试清除搜索或取消「仅异常」。", 13)); return; }
            var selected = new List<Button>();
            Grid LineCells(FrameworkElement a, FrameworkElement b, FrameworkElement c, FrameworkElement d) =>
                Cols((1.1, a), (1.1, b), (tight ? 1.5 : 3, c), (1, d));
            rows.Children.Add(Anchor(LineCells(Small("起点"), Small("通道 / 总线"), Small("数据"), Small("状态")), 8, 2, 8, 2));
            foreach (var frame in logicMatches.Skip(logicRow * LogicRows).Take(LogicRows))
            {
                var button = Btn("", () => { }, "", "flat", "定位 " + frame.Source + " · " + frame.Start);
                button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                string hex = Packet.FormatHex(frame.Bytes);
                string shown = frame.Bus == "UART" ? frame.Text + "   ·   " + hex : frame.Meaning + "   ·   " + hex;
                button.Content = LineCells(Mono(LogicPulse.Duration(frame.Start, wave.Rate), 12),
                    T(frame.Source, 12, true, LyLinkWatchPlot.ColorHex(frame.Channel, dark)),
                    T(shown, 13), T(frame.Status, 12, false, frame.Status == "正常" ? Green : Red));
                selected.Add(button);
                button.Click += (_, _) =>
                {
                    foreach (var row in selected) row.Background = row == button ? B(Soft) : null;
                    long end = Math.Min(frame.End, wave.Count - 1);
                    plot.Update(LogicViewport.Fit(wave.Count, (frame.Start + end) / 2d, 1.6 * (end - frame.Start)),
                        frame.Start, end, 0);
                    detail.Children.Clear();
                    string lead = $"{frame.Source}   ·   {frame.Symbols.Length:N0} B   ·   {frame.Meaning}   {frame.Status}";
                    detail.Children.Add(Wrap(lead, 13, Ink));
                    if (LyLinkLogic.I2cHint(frame) is { Length: > 0 } hint)
                        detail.Children.Add(Wrap(hint, 13, Gold));
                    var bytes = H(4);
                    int firstByte = 0;
                    void ShowBytes()
                    {
                        bytes.Children.Clear();
                        bytes.Children.Add(Allow(Btn("", () => { firstByte -= 8; ShowBytes(); }, "\uE76B", "flat", "上一组字节"), firstByte > 0));
                        bytes.Children.Add(Small($"#{firstByte + 1}"));
                        for (int i = firstByte; i < Math.Min(firstByte + 8, frame.Symbols.Length); i++)
                        {
                            var symbol = frame.Symbols[i];
                            var cell = Btn($"{symbol.Value:X2}", () =>
                            {
                                plot.Update(LogicViewport.Fit(wave.Count, (symbol.Start + symbol.End) / 2d,
                                    Math.Max(24, (symbol.End - symbol.Start) * 2.2)),
                                    symbol.Start, Math.Min(wave.Count - 1, symbol.End), 0);
                                plot.StartBringIntoView();
                            }, "", "flat", $"第 {i + 1} 字节，样点 {symbol.Start} – {symbol.End - 1}" +
                                (symbol.Nack ? " · NACK" : "") + (symbol.Error == null ? "" : $" · {symbol.Error}"));
                            cell.Background = B(symbol.Error != null || symbol.Nack ? Bg : Soft);
                            bytes.Children.Add(cell);
                        }
                        bytes.Children.Add(Allow(Btn("", () => { firstByte += 8; ShowBytes(); }, "\uE76C", "flat", "下一组字节"), firstByte + 8 < frame.Symbols.Length));
                    }
                    ShowBytes();
                    detail.Children.Add(bytes);
                    var text = Wrap(hex + (frame.Bus == "UART" ? "\n" + frame.Text : ""), 13, Blue);
                    text.IsTextSelectionEnabled = true;
                    detail.Children.Add(new ScrollViewer { Content = text, MaxHeight = 116 });
                    plot.StartBringIntoView();
                };
                rows.Children.Add(button);
            }
        }
        void Filter()
        {
            if (!LogicIdle) return;
            logicErrors = errors.IsChecked == true;
            logicQuery = query.Text.Trim();
            logicMatches = report.Filter(0, wave.Count, -1, logicErrors, logicQuery).Where(f => visibleBuses.Contains(f.Bus)).ToArray();
            plot.SetFrames(logicMatches);
            logicRow = 0;
            ShowRows();
        }
        query.TextChanged += (_, _) => logicDraft = query.Text;
        query.KeyDown += (_, args) => { if (args.Key == VirtualKey.Enter) { args.Handled = true; Filter(); } };
        errors.Click += (_, _) => Filter();
        var search = Between(query, H(4, Allow(Btn("搜索", Filter), LogicIdle),
            Allow(Link("清空", () =>
            {
                query.Text = "";
                errors.IsChecked = false;
                logicHiddenBuses.Clear();
                visibleBuses.UnionWith(buses);
                foreach (var element in busToggles.Children.OfType<CheckBox>()) element.IsChecked = true;
                Filter();
            }), LogicIdle), errors));
        var paging = H(4, Btn("", () => { if (logicRow > 0) { logicRow--; ShowRows(); } }, "\uE76B", "flat", "上一页"),
            Btn("", () => { if ((logicRow + 1) * LogicRows < logicMatches.Length) { logicRow++; ShowRows(); } }, "\uE76C", "flat", "下一页"),
            exportFrames);
        foreach (string busName in buses)
        {
            var box = new CheckBox { Content = busName, IsChecked = visibleBuses.Contains(busName), IsEnabled = LogicIdle, MinWidth = 0 };
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true) { visibleBuses.Add(busName); logicHiddenBuses.Remove(busName); }
                else { visibleBuses.Remove(busName); logicHiddenBuses.Add(busName); }
                Filter();
            };
            busToggles.Children.Add(box);
        }
        if (buses.Length > 1) body.Children.Add(busToggles);
        body.Children.Add(search);
        body.Children.Add(Rule());
        body.Children.Add(rows);
        body.Children.Add(detail);
        body.Children.Add(Between(count, paging));
        ShowRows();
        return Panel(body, 13);
    }
}
