using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    static readonly long[] RtosWidths = [1000, 5000, 20000, 100000, 500000, 2000000, 0];
    int rtosWidth = 3, rtosMode, rtosEventPage;
    long? rtosPosition;
    long rtosSegment;

    void ResetRtosTraceView()
    {
        rtosPosition = null;
        rtosSegment = 0;
        rtosEventPage = rtosMode = 0;
    }

    static string RtosGapName(LyLinkRtosGap reason) => reason switch
    {
        LyLinkRtosGap.Sequence => "序号缺失",
        LyLinkRtosGap.Transport => "监听中断",
        LyLinkRtosGap.Invalid => "异常事件",
        LyLinkRtosGap.Unrecorded => "未记录",
        LyLinkRtosGap.Restart => "重新分段",
        _ => ""
    };

    private FrameworkElement RtosTracePage()
    {
        const int laneLimit = 8;
        var reader = rtosTrace;
        reader.Paint = null;
        bool live = reader.Running;
        var capture = reader.Capture;
        var body = V(10, RtosHeader(reader));
        var note = Wrap("", 12);
        var export = Btn("导出 CSV", () => RtosCsv(true), "\uE74E", "link");
        ToolTipService.SetToolTip(export, "导出点击时保留的全部区间和缺失记录，不受当前筛选影响");
        export.IsEnabled = capture?.Count > 0;
        var files = H(6, Allow(Btn("打开 CSV", () => RtosCsv(false), "\uE8E5", "link"), !live), export, Allow(Link("官网三列", () => RtosCsv(true, true)), capture?.Count > 0));
        note.Text = "可打开完整记录或官网三列 CSV，最多保留 20,000 个区间。";
        body.Children.Add(tight ? V(5, files, note) : Between(note, files));
        if (capture == null)
        {
            body.Children.Add(RtosIntro(reader));
            return body;
        }
        if (capture.Count == 0)
        {
            var waiting = Wrap("", 13, Gold);
            body.Children.Add(Panel(V(9, Center(I("\uE9D9", 30, Blue)),
                Center(T(live ? "等待相邻任务切入事件" : "未收到完整调度区间", 17, true)),
                Center(Wrap("需要 @LY1,E 调度事件。仅发送任务快照无法生成甘特图。", 13)),
                Center(waiting), Center(Link("查看协议", () => RtosHelp(true)))), 26));
            void WaitForEvents()
            {
                if (capture.Count > 0) { Render(); return; }
                waiting.Text = $"完整快照 {capture.SnapshotCount:N0} 批  ·  异常 {capture.Invalid:N0} 行  ·  接收丢失 {capture.DroppedBytes:N0} B";
            }
            reader.Paint = WaitForEvents;
            WaitForEvents();
            return body;
        }
        var initial = capture.Intervals();
        var segments = initial.Select(r => r.Segment).Distinct().ToArray();
        int chosen = Array.IndexOf(segments, rtosSegment);
        if (chosen < 0) chosen = segments.Length - 1;
        if (live) rtosSegment = 0;
        else rtosSegment = segments[chosen];
        var header = Wrap("", 13, Ink);
        var legend = Wrap("", 12);
        var plot = new LyLinkRtosPlot();
        AutomationProperties.SetName(plot, "调度甘特图，停止后点击两次测量时间差");
        var measure = Wrap("", 12, Blue);
        plot.Measurement = text => measure.Text = text;
        var stats = V(5);
        var lanePaging = V(1);
        var controls = V(7);
        var summary = V(7);
        var segmentInfo = V(6);
        var position = new Slider { Minimum = 0, Maximum = 1, StepFrequency = 1, IsThumbToolTipEnabled = false };
        AutomationProperties.SetName(position, "移动调度窗口，单位为微秒");
        var playback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var play = Btn("", () => { }, "\uE768", "flat", "按每秒一个窗口回放或暂停");
        var playState = Small("回放");
        bool moving = false;
        long last = -1, displayedSnapshots = -1;
        LyLinkRtosWindow? shown = null;
        var transport = Cols((-1, H(3, play, playState)), (1, Anchor(position, 9, 0, 9)),
            (-1, Link("最新", () => { EndPlayback(); rtosPosition = null; reader.Paint?.Invoke(); })));
        void EndPlayback()
        {
            playback.Stop();
            playState.Text = "回放";
            play.Content = I("\uE768", 15);
        }
        void Seek(long value)
        {
            rtosPosition = value;
            reader.ListIndex = rtosEventPage = 0;
            Paint(true);
        }
        void Advance()
        {
            if (shown == null || live || page != 21 || disposed || modal) { EndPlayback(); return; }
            long limit = shown.LastUs - shown.WidthUs;
            long next = Math.Min(limit, shown.StartUs + Math.Max(1, shown.WidthUs / 10));
            Seek(next);
            if (next >= limit) EndPlayback();
        }
        playback.Tick += (_, _) => Advance();
        play.Unloaded += (_, _) => EndPlayback();
        play.Click += (_, _) =>
        {
            if (playback.IsEnabled) { EndPlayback(); return; }
            if (shown == null || live) return;
            if (shown.EndUs == shown.LastUs) Seek(shown.FirstUs);
            play.Content = I("\uE769", 15);
            playState.Text = "暂停";
            playback.Start();
        };
        position.ValueChanged += (_, e) =>
        {
            if (moving || live) return;
            EndPlayback();
            Seek((long)e.NewValue);
        };
        var filter = RtosFilter(reader, () => { rtosEventPage = 0; Paint(true); });
        var width = Select("调度时间窗口", ["1 ms", "5 ms", "20 ms", "100 ms", "500 ms", "2 s", "全部"], rtosWidth, i =>
        {
            EndPlayback();
            if (shown != null && !live && shown.EndUs == shown.LastUs) rtosPosition = null;
            rtosWidth = i;
            reader.ListIndex = rtosEventPage = 0;
            Paint(true);
        }, 107);
        var mode = Select("统计与调度事件", ["任务占比", "调度事件", "仅看缺失"], rtosMode,
            i => { rtosMode = i; rtosEventPage = 0; Paint(true); }, 118);
        var display = H(6, filter, width, mode);
        var title = H(7, T("调度甘特图", 15, true), Badge(live ? "实时跟随" : "离线测量"));
        controls.Children.Add(narrow ? V(6, title, display) : Between(title, display));
        if (!live && segments.Length > 1)
        {
            void Segment(int delta)
            {
                int index = Math.Clamp(chosen + delta, 0, segments.Length - 1);
                rtosSegment = segments[index];
                rtosPosition = null;
                reader.ListIndex = rtosEventPage = 0;
                Render();
            }
            segmentInfo.Children.Add(Between(Wrap($"时间段 {segments[chosen]:N0}  ·  不跨计时中断测量", 12, Gold),
                H(5, Allow(Btn("上一段", () => Segment(-1)), chosen > 0),
                    Allow(Btn("下一段", () => Segment(1)), chosen < segments.Length - 1))));
        }
        controls.Children.Add(segmentInfo);
        controls.Children.Add(header);
        controls.Children.Add(plot);
        controls.Children.Add(legend);
        controls.Children.Add(measure);
        if (!live)
        {
            controls.Children.Add(transport);
            var gaps = initial.Where(r => r.Segment == rtosSegment && r.IsGap).ToArray();
            if (gaps.Length > 0)
            {
                int index = -1;
                var caption = Small($"本段有 {gaps.Length} 处缺失");
                void Jump(int step)
                {
                    EndPlayback();
                    index = index < 0 ? (step > 0 ? 0 : gaps.Length - 1) : (index + step + gaps.Length) % gaps.Length;
                    var gap = gaps[index];
                    caption.Text = $"{index + 1}/{gaps.Length}  ·  {gap.StartUs:N0} µs  ·  {RtosGapName(gap.Gap)}";
                    Seek(gap.StartUs - (shown?.WidthUs ?? 0) / 3);
                }
                controls.Children.Add(Between(caption, H(5, Link("上一处缺失", () => Jump(-1)), Link("下一处缺失", () => Jump(1)))));
            }
        }
        controls.Children.Add(lanePaging);
        body.Children.Add(Panel(controls, 13));
        body.Children.Add(Panel(V(9, summary, stats,
            Wrap("时间以每段首个切入事件为零点。图中刻度相对当前窗口起点，斜纹为缺失区间。占比按整个窗口计算，包含中断和调度开销。", 12)), 13));

        void Paint(bool force)
        {
            note.Text = $"保留 {capture.Count:N0} / {capture.Total:N0} 条    ·    缺失或分段 {capture.Gaps:N0} 次" +
                (capture.Invalid > 0 ? $"    ·    异常 {capture.Invalid:N0} 行" : "") +
                (capture.DroppedBytes > 0 ? $"    ·    接收丢失 {capture.DroppedBytes:N0} B" : "") +
                (capture.Snapshot is { TargetDropped: > 0 } snapshot ? $"    ·    目标累计丢弃 {snapshot.TargetDropped:N0} 个事件" : "");
            if (!force && last == capture.Total && displayedSnapshots == capture.SnapshotCount) return;
            last = capture.Total;
            displayedSnapshots = capture.SnapshotCount;
            var records = live ? capture.Intervals() : initial;
            var window = LyLinkRtosWindow.Create(records, live ? 0 : rtosSegment, RtosWidths[rtosWidth], live ? null : rtosPosition);
            if (shown?.StartUs != window.StartUs || shown.EndUs != window.EndUs || shown.Segment != window.Segment)
                measure.Text = live ? "悬停查看区间。停止并保留后可拖动时间轴、放置 A/B 游标。" : "在图中点击两次放置 A/B 游标，第三次点击重新测量。";
            shown = window;
            if (!live)
            {
                moving = true;
                long span = window.LastUs - window.FirstUs - window.WidthUs;
                transport.Visibility = span > 0 ? Visibility.Visible : Visibility.Collapsed;
                position.Maximum = Math.Max(window.FirstUs + 1, window.LastUs - window.WidthUs);
                position.Minimum = window.FirstUs;
                position.Value = window.StartUs;
                moving = false;
            }
            var matching = window.Tasks.Where(task => RtosMatches(reader.Filter, task.Id, task.Name)).ToArray();
            int pages = Math.Max(1, (matching.Length + laneLimit - 1) / laneLimit);
            reader.ListIndex = Math.Clamp(reader.ListIndex, 0, pages - 1);
            var lanes = matching.Skip(reader.ListIndex * laneLimit).Take(laneLimit).ToArray();
            plot.Update(window, lanes, dark, !live);
            long longest = window.Rows.Where(r => !r.IsGap && RtosMatches(reader.Filter, r.TaskId, r.Name))
                .Select(r => Math.Min(window.EndUs, r.EndUs) - Math.Max(window.StartUs, r.StartUs)).DefaultIfEmpty().Max();
            header.Text = $"段 {window.Segment:N0}    ·    {window.StartUs:N0} — {window.EndUs:N0} µs    ·    窗口 {window.WidthUs:N0} µs    ·    最长连续运行 {longest:N0} µs";
            string unknown = $"缺失 {window.UnknownUs:N0} µs";
            legend.Text = $"显示 {lanes.Length} / {matching.Length} 个匹配任务    ·    {window.Rows.Length:N0} 条记录    ·    {unknown}" +
                (window.Rows.Any(row => row.Gap == LyLinkRtosGap.Restart) ? "    ·    计时或序号重置" : "");
            lanePaging.Children.Clear();
            if (pages > 1) lanePaging.Children.Add(RtosPages(reader, pages, () => Paint(true)));
            summary.Children.Clear();
            stats.Children.Clear();
            if (rtosMode == 0)
            {
                summary.Children.Add(Between(T("可见任务 · 窗口占比", 14, true), T(unknown, 13, true, window.UnknownUs > 0 ? Gold : Muted)));
                if (lanes.Length == 0)
                {
                    stats.Children.Add(Center(Small("当前时间范围内没有匹配任务")));
                    return;
                }
                Grid Row(FrameworkElement name, FrameworkElement bar, FrameworkElement ratio, FrameworkElement time, FrameworkElement count) =>
                    Cols((1.7, name), (1.5, Anchor(bar, 8, 0, 10)), (.75, ratio), (1.2, time), (.7, count));
                stats.Children.Add(Row(Small("任务 ID 与名称"), Small("整个窗口"), Small("占比"), Small("时间 · µs"), Small("区间数")));
                stats.Children.Add(Rule());
                foreach (var task in lanes)
                {
                    string color = LyLinkWatchPlot.ColorHex((int)(task.Id & 7), dark);
                    double fraction = window.WidthUs > 0 ? (double)task.TimeUs / window.WidthUs : 0;
                    var bar = Middle(new ProgressBar { Minimum = 0, Maximum = 1, Value = fraction, Foreground = B(color), Height = 7 });
                    var label = T($"#{task.Id}  {task.Name}", 13, true, color);
                    ToolTipService.SetToolTip(label, label.Text);
                    stats.Children.Add(Row(label, bar, T(window.WidthUs > 0 ? $"{fraction:P1}" : "—", 13),
                        Mono($"{task.TimeUs:N0}", 13), Mono($"{task.Intervals:N0}", 13)));
                }
            }
            else
            {
                RtosEvents(window, reader.Filter, summary, stats, () => Paint(true));
            }
        }
        reader.Paint = () => Paint(!live);
        Paint(true);
        return body;
    }

    void RtosEvents(LyLinkRtosWindow window, string filter, StackPanel summary, StackPanel list, Action update)
    {
        const int perPage = 10;
        var rows = window.Rows.Where(row => row.IsGap || rtosMode == 1 && RtosMatches(filter, row.TaskId, row.Name)).Reverse().ToArray();
        int pages = Math.Max(1, (rows.Length + perPage - 1) / perPage);
        rtosEventPage = Math.Clamp(rtosEventPage, 0, pages - 1);
        summary.Children.Add(Between(T($"窗口事件 · {rows.Length:N0} 条", 14, true), Small("最新在前 · 显示完整区间时长")));
        if (rows.Length == 0) { list.Children.Add(Center(Small("没有符合条件的事件"))); return; }
        Grid Row(FrameworkElement sequence, FrameworkElement task, FrameworkElement start, FrameworkElement length) =>
            Cols((1.2, sequence), (2.2, task), (1.8, start), (1.5, length));
        list.Children.Add(Row(Small("事件序号"), Small("任务 / 缺失原因"), Small("起点 · µs"), Small("时长 · µs")));
        list.Children.Add(Rule());
        foreach (var row in rows.Skip(rtosEventPage * perPage).Take(perPage))
        {
            string reason = row.IsGap ? RtosGapName(row.Gap) + (row.Missing > 0 ? $" · {row.Missing:N0} 个" : "") : $"#{row.TaskId}  {row.Name}";
            var grid = Row(Mono(row.Sequence.ToString(), 13), T(reason, 13, row.IsGap, row.IsGap ? Gold : Ink),
                Mono($"{row.StartUs:N0}", 13), Mono(row.Gap == LyLinkRtosGap.Restart ? "未知" : $"{row.DurationUs:N0}", 13));
            ToolTipService.SetToolTip(grid, $"事件 {row.Sequence}  ·  {reason}  ·  {row.StartUs:N0} — {row.EndUs:N0} µs");
            list.Children.Add(grid);
        }
        if (pages == 1) return;
        void Step(int delta) { rtosEventPage += delta; update(); }
        list.Children.Add(Between(Small($"第 {rtosEventPage + 1} / {pages} 页"), H(6,
            Allow(Link("上一页", () => Step(-1)), rtosEventPage > 0),
            Allow(Link("下一页", () => Step(1)), rtosEventPage + 1 < pages))));
    }
}
