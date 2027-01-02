using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    static readonly string[] RtosStates = ["运行", "就绪", "阻塞", "挂起", "已删除", "未知"];
    static readonly int[] RtosStackThresholds = [0, 128, 256, 512, 1024];

    FrameworkElement RtosPages(RtosReader reader, int pages, Action update)
    {
        void Move(int delta) { reader.ListIndex = Math.Clamp(reader.ListIndex + delta, 0, pages - 1); update(); }
        return Between(Small($"第 {reader.ListIndex + 1} / {pages} 页"), H(5,
            Allow(Btn("", () => Move(-1), "\uE76B", "flat", "上一页"), reader.ListIndex > 0),
            Allow(Btn("", () => Move(1), "\uE76C", "flat", "下一页"), reader.ListIndex + 1 < pages)));
    }

    private FrameworkElement RtosPage()
    {
        var reader = rtosTasks;
        reader.Paint = null;
        var body = V(10, RtosHeader(reader));
        if (reader.Capture is not { } capture)
        {
            body.Children.Add(RtosIntro(reader));
            return body;
        }
        bool frozen = rtosFrozen != null;
        var status = Wrap("", 13);
        var details = Wrap("", 12);
        var alert = Wrap("", 13, Gold);
        var rows = V(6);
        var summary = V(6);
        LyLinkRtosSnapshot? displayed = null;
        var interval = Select("刷新间隔", rtosRefreshMs.Select(ms => $"{ms} ms").ToArray(), rtosRefresh,
            i => { rtosRefresh = i; reader.NextPaint = 0; }, 117);
        interval.IsEnabled = reader.Running && !frozen;
        var freeze = Btn(frozen ? "恢复刷新" : "冻结画面", () =>
        {
            if (!reader.Running || capture.Snapshot == null) return;
            rtosFrozen = frozen ? null : capture.Snapshot;
            Render();
        }, frozen ? "\uE768" : "\uE769");
        var refreshOnce = Btn("", () => { }, "\uE72C", "flat", "显示最新完整快照");
        refreshOnce.Click += (_, _) =>
        {
            if (frozen) rtosFrozen = capture.Snapshot;
            Refresh(true);
        };
        var filter = RtosFilter(reader, () => Refresh(true));
        var sort = Select("任务排序", ["任务 ID", "优先级降序", "栈余量升序", "按状态"], rtosSort, i =>
        { rtosSort = i; reader.ListIndex = 0; Refresh(true); }, 125);
        var threshold = Select("低栈余量提示", RtosStackThresholds.Select(value => value == 0 ? "关闭提示" : $"低于 {value} B").ToArray(),
            rtosThreshold, i => { rtosThreshold = i; Refresh(true); }, 133);
        var timing = H(6, Small("刷新"), interval, freeze, refreshOnce);
        var filters = H(7, filter, sort, threshold);
        body.Children.Add(Panel(V(9, tight ? V(6, status, timing) : Between(status, timing), summary, details, alert), 14));
        body.Children.Add(Panel(V(10, narrow ? V(7, T("任务列表", 15, true), filters) : Between(T("任务列表", 15, true), filters),
            rows, Wrap("栈余量为任务自创建以来的最小空闲字节数。提示阈值仅用于本页标记。冻结与刷新都不会向目标发送命令。", 12)), 14));
        void Refresh(bool force)
        {
            var snapshot = rtosFrozen ?? capture.Snapshot;
            freeze.IsEnabled = refreshOnce.IsEnabled = reader.Running && capture.Snapshot != null;
            long age = snapshot == null ? 0 : Math.Max(0, Environment.TickCount64 - snapshot.ReceivedMs);
            status.Text = snapshot == null ? reader.Running ? "等待完整任务快照…" : "没有完整快照" :
                $"批次 #{snapshot.Batch}   ·   " + (!reader.Running ? "已停止" : frozen ? "已冻结" : $"{age / 1000d:0.0} s 前收到");
            details.Text = $"完整 {capture.SnapshotCount:N0} 批    ·    未完成 {capture.Incomplete:N0} 批    ·    异常 {capture.Invalid:N0} 行" +
                (capture.Expected > 0 ? $"    ·    收集中 {capture.Pending}/{capture.Expected}" : "") +
                (capture.DroppedBytes > 0 ? $"    ·    接收丢失 {capture.DroppedBytes:N0} B" : "") +
                (snapshot == null ? "" : $"    ·    目标累计丢弃 {snapshot.TargetDropped:N0} 个切换事件");
            alert.Text = capture.CapacityExceeded ? "任务数量为 0 或超过 256，保留此前完整快照。请检查目标端任务容量。" :
                reader.Running && !frozen && age > 3000 ? "已有 3 秒未收到新快照，请检查目标输出。下方显示最近一次完整快照。" :
                frozen ? "画面已冻结，仍在接收。点击刷新可单次查看最新快照。" : "";
            alert.Visibility = alert.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (snapshot == null)
            {
                if (rows.Children.Count == 0) rows.Children.Add(Wrap("等待 @LY1,B 及同批所有 @LY1,T 记录。常规日志与变量行会自动跳过。", 13));
                return;
            }
            if (!force && displayed == snapshot) return;
            displayed = snapshot;
            int low = RtosStackThresholds[rtosThreshold];
            summary.Children.Clear();
            var all = snapshot.Tasks;
            var recent = capture.RecentBatches.TakeWhile(x => x != snapshot).ToArray();
            if (frozen && !capture.RecentBatches.Contains(snapshot)) recent = [];
            if (recent.LastOrDefault() is { } previous)
            {
                var oldSet = previous.Tasks.Select(t => (t.Id, t.Name)).ToHashSet();
                var newSet = all.Select(t => (t.Id, t.Name)).ToHashSet();
                summary.Children.Add(Small($"相比上一批    新增 {newSet.Except(oldSet).Count()}    ·    消失 {oldSet.Except(newSet).Count()}"));
            }
            int warningCount = all.Count(task => task.StackBytes < low);
            FrameworkElement Metric(string label, int value, string color) => V(3, Small(label), T(value.ToString("N0"), 20, true, color));
            summary.Children.Add(Cols((1, Metric("任务", all.Count, Ink)),
                (1, Metric("运行", all.Count(task => task.State == LyLinkRtosState.Running), Green)),
                (1, Metric("就绪", all.Count(task => task.State == LyLinkRtosState.Ready), Blue)),
                (1, Metric("阻塞", all.Count(task => task.State == LyLinkRtosState.Blocked), Ink)),
                (1, Metric("栈余量提示", warningCount, warningCount > 0 ? Gold : Muted))));
            var matched = all.Where(task => RtosMatches(reader.Filter, task.Id, task.Name));
            var tasks = (rtosSort switch
            {
                1 => matched.OrderByDescending(task => task.Priority),
                2 => matched.OrderBy(task => task.StackBytes),
                3 => matched.OrderBy(task => task.State),
                _ => matched.OrderBy(task => task.Id)
            }).ThenBy(task => task.Id).ToArray();
            const int pageSize = 12;
            int pages = Math.Max(1, (tasks.Length + pageSize - 1) / pageSize);
            reader.ListIndex = Math.Clamp(reader.ListIndex, 0, pages - 1);
            rows.Children.Clear();
            if (tasks.Length == 0) { rows.Children.Add(Center(Small("没有匹配的任务"))); return; }
            Grid Row(FrameworkElement id, FrameworkElement name, FrameworkElement state, FrameworkElement priority, FrameworkElement stack) =>
                Cols((1.1, id), (2, name), (1.25, state), (1, priority), (1.45, stack));
            rows.Children.Add(Row(Small("ID"), Small("名称"), Small("状态"), Small("优先级"), Small("最小栈余量")));
            rows.Children.Add(Rule());
            foreach (var task in tasks.Skip(reader.ListIndex * pageSize).Take(pageSize))
            {
                string color = task.State switch
                {
                    LyLinkRtosState.Running => Green,
                    LyLinkRtosState.Ready => Blue,
                    LyLinkRtosState.Deleted => Red,
                    _ => Muted
                };
                bool warn = task.StackBytes < low;
                var trend = recent.TakeLast(7).Select(b => b.Tasks.FirstOrDefault(t => t.Id == task.Id && t.Name == task.Name)?.StackBytes)
                    .Append(task.StackBytes).ToArray();
                var historyText = string.Join(" → ", trend.Select(x => x?.ToString() ?? "—"));
                var row = Row(Mono($"#{task.Id}", 13, Muted), T(task.Name == "" ? "未命名" : task.Name, 13, true),
                    Left(Badge(RtosStates[(int)task.State], color, Bg, true)), Mono(task.Priority.ToString(), 13),
                    V(1, T($"{task.StackBytes:N0} B" + (warn ? "  ↓" : ""), 13, warn, warn ? Gold : Ink),
                        Small(string.Join(" → ", trend.TakeLast(3).Select(x => x?.ToString() ?? "—")))));
                ToolTipService.SetToolTip(row, $"#{task.Id}  {task.Name}  ·  优先级 {task.Priority}  ·  最小栈余量 {historyText} B");
                rows.Children.Add(Anchor(row, 0, 2, 0, 2));
            }
            if (pages > 1) rows.Children.Add(RtosPages(reader, pages, () => Refresh(true)));
        }
        reader.Paint = () => Refresh(false);
        Refresh(true);
        return body;
    }
}
