using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    // Independent consumers of the existing RX stream. Neither controls the probe or sends commands.
    private sealed class RtosReader(bool trace)
    {
        public bool Trace => trace;
        public int Page => trace ? 21 : 20;
        public bool Running;
        public int Source;
        public LyLinkRtos? Capture;
        public LyLinkRtosExample? Demo;
        public LyLinkMonitor? Monitor;
        public long InitialBytes;
        public uint Baud;
        public bool Rtt;
        public string Status = "", Origin = "", Filter = "";
        public int ListIndex;
        public long NextPaint;
        public Action? Paint;
        public bool HasData => Running || Capture is { Snapshot: not null } or { Count: > 0 };
    }

    readonly RtosReader rtosTasks = new(false), rtosTrace = new(true);
    readonly DispatcherTimer rtosTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly int[] rtosRefreshMs = [250, 500, 1000, 2000];
    int rtosRefresh = 1, rtosSort, rtosThreshold = 1;
    LyLinkRtosSnapshot? rtosFrozen;
    bool RtosHasData => rtosTrace.HasData || rtosTasks.HasData;
    bool RtosConnected(RtosReader reader) => listening && LyLinkRoute.From(radio) is { CanSend: true } route && (!reader.Trace || route.Mac == null);
    bool RtosCurrent(RtosReader reader) => !disposed && !modal && reader.Page == page;

    void DisposeRtos()
    {
        rtosTimer.Stop();
        rtosTimer.Tick -= TickRtos;
        foreach (var reader in new[] { rtosTasks, rtosTrace })
        {
            reader.Running = false;
            reader.Paint = null;
            reader.Monitor = null;
            reader.Demo = null;
        }
    }

    void RtosSet(RtosReader reader, LyLinkRtos? capture, string origin)
    {
        reader.Capture = capture;
        reader.Origin = origin;
        reader.Status = reader.Filter = "";
        reader.ListIndex = 0;
        reader.NextPaint = 0;
        reader.Paint = null;
        if (reader.Trace) ResetRtosTraceView();
        else rtosFrozen = null;
    }

    async void RtosStart(RtosReader reader, bool example = false)
    {
        if (!RtosCurrent(reader) || reader.Running) return;
        bool demo = example || reader.Source == 1;
        if (reader.HasData && !await Dialog("重新采集", Wrap(reader.Trace ?
            "这将替换当前 Trace 区间。如需保留，请先导出 CSV。" : "这将清除当前任务快照并等待新的完整批次。"), "重新开始")) return;
        if (!RtosCurrent(reader) || reader.Running) return;
        var capture = new LyLinkRtos(reader.Trace);
        if (demo)
        {
            reader.Source = 1;
            reader.Demo = new();
            RtosSet(reader, capture, "单核示例 · 模拟数据");
            reader.Demo.Step(capture, Environment.TickCount64, reader.Trace);
        }
        else
        {
            if (!await StartCapture(reader.Page, reader.Trace) || monitor.Last is not { } frame) return;
            reader.Monitor = monitor;
            reader.InitialBytes = monitor.InitialBytes;
            reader.Rtt = frame.Rtt;
            reader.Baud = frame.BaudRate;
            capture.Discontinuity(); // Start on a clean LF boundary, excluding any fragment in progress.
            RtosSet(reader, capture, $"{RouteName}  ·  {session?.Hid.Serial}  ·  " + (frame.Rtt ? "RTT" : $"UART {frame.BaudRate} Bd"));
        }
        error = "";
        reader.Running = true;
        if (!rtosTimer.IsEnabled)
        {
            rtosTimer.Tick += TickRtos;
            rtosTimer.Start();
        }
        Render();
    }

    void RtosStop(RtosReader reader, string reason = "已停止，记录保留在本窗口。")
    {
        reader.Running = false;
        ReleaseCapture();
        reader.Demo = null;
        reader.Monitor = null;
        reader.Status = reason;
        if (!reader.Trace) rtosFrozen = null;
        if (!rtosTrace.Running && !rtosTasks.Running)
        {
            rtosTimer.Stop();
            rtosTimer.Tick -= TickRtos;
        }
        if (page == reader.Page && !disposed) Render();
    }

    async void RtosClear(RtosReader reader)
    {
        if (!RtosCurrent(reader) || reader.Running) return;
        if (reader.HasData && !await Dialog("清空记录", Wrap("只清空本页记录，监听日志与其他页面保持不变。"), "清空")) return;
        if (!RtosCurrent(reader) || reader.Running) return;
        RtosSet(reader, null, "");
        Render();
    }

    void AcceptRtosTap(LyLinkTapFrame frame)
    {
        void Feed(RtosReader reader)
        {
            if (!reader.Running || reader.Demo != null || reader.Capture is not { } active) return;
            if (!RtosConnected(reader) || monitor != reader.Monitor || reader.Baud != frame.BaudRate || reader.Rtt != frame.Rtt)
            { RtosStop(reader, "监听来源、通道或波特率已更改，原记录已保留。"); return; }
            if (frame.Syncing || frame.LineError || reader.InitialBytes != monitor.InitialBytes)
            {
                reader.InitialBytes = monitor.InitialBytes;
                active.Discontinuity(frame.Dropped);
                return;
            }
            if (frame.Dropped > 0) active.Discontinuity(frame.Dropped);
            active.Push(frame.Data, Environment.TickCount64);
        }
        Feed(rtosTasks);
        Feed(rtosTrace);
    }

    void TickRtos(object? sender, object args)
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        void Update(RtosReader reader)
        {
            if (!reader.Running || reader.Capture == null) return;
            if (reader.Demo != null) reader.Demo.Step(reader.Capture, now, reader.Trace);
            else if (!RtosConnected(reader) || monitor != reader.Monitor)
            { RtosStop(reader, "接收已停止或切换来源，记录已保留。"); return; }
            if (!visible || page != reader.Page || modal || now < reader.NextPaint) return;
            reader.NextPaint = now + (reader.Trace ? 200 : rtosRefreshMs[rtosRefresh]);
            reader.Paint?.Invoke();
        }
        Update(rtosTasks);
        Update(rtosTrace);
    }

    async void RtosCsv(bool save, bool simple = false)
    {
        var reader = rtosTrace;
        if (!RtosCurrent(reader) || XamlRoot == null || !save && reader.Running) return;
        if (simple && !await Dialog("导出官网三列格式", Wrap("仅保存开始、结束时间和任务名。同名任务合并显示，任务编号、事件序号和丢失原因将省略。需要完整记录时请选择「导出 CSV」。"), "继续")) return;
        if (!save && reader.HasData && !await Dialog("打开调度记录", Wrap("打开后替换当前 Trace 记录。任务快照页保持不变。"), "选择文件")) return;
        if (!RtosCurrent(reader) || XamlRoot == null) return;
        modal = true;
        try
        {
            var window = XamlRoot.ContentIslandEnvironment.AppWindowId;
            if (save)
            {
                if (reader.Capture is not { Count: > 0 } capture) return;
                var rows = capture.Intervals();
                var picker = new FileSavePicker(window)
                { SuggestedFileName = $"RTOS-Trace-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".csv" };
                picker.FileTypeChoices.Add("RTOS Trace", [".csv"]);
                if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
                if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || File.Exists(path))
                    throw new IOException("请选择新的 .csv 文件。");
                byte[] bytes = await Task.Run(() => Encoding.UTF8.GetBytes("\uFEFF" + (simple ? LyLinkRtos.SimpleCsv(rows) : LyLinkRtos.Csv(rows))));
                await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                await file.WriteAsync(bytes);
                await file.FlushAsync();
                reader.Status = $"已导出 {rows.Length:N0} 条记录 · {Path.GetFileName(path)}";
            }
            else
            {
                var picker = new FileOpenPicker(window);
                picker.FileTypeFilter.Add(".csv");
                if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
                var archive = await Task.Run(() => LyLinkRtos.OpenCsv(path));
                if (disposed) return;
                RtosSet(reader, archive, "离线 · " + Path.GetFileName(path));
                if (archive.FromSimpleTable) reader.Status = "官网三列格式 · 同名任务按名称归组，图中编号为本地分组编号。空档按未记录处理。";
            }
            error = "";
        }
        catch (Exception ex) { if (!disposed) error = "Trace CSV 操作失败。" + ex.Message; }
        finally { modal = false; Render(); }
    }

    async void RtosHelp(bool trace)
    {
        var body = V(11, T("单核 FreeRTOS · @LY1 文本流", 15, true),
            Wrap("在目标程序中接入 ly_freertos.c，开启 configUSE_TRACE_FACILITY。用监视任务定期发送完整快照，每行以 LF 或 CRLF 结束。"),
            Box(FlashText("@LY1,B,7,2,0\n@LY1,T,7,1,0,2,600,Control\n@LY1,T,7,2,1,0,480,IDLE"), Bg, 10),
            Wrap("B 声明批次、任务数、目标累计丢弃事件数。T 携带批次、任务 ID、状态、优先级、历史最小空闲栈字节数和任务名。建议每 500 至 1000 ms 发送一次。", 13));
        if (trace)
        {
            body.Children.Add(Box(FlashText("@LY1,E,30,1000,1,300,2,700,1"), Bg, 10));
            body.Children.Add(Wrap("切入钩子记录任务 ID 和微秒计时，监视任务批量输出 E 行。间隔按相邻切入时间计算，含中断及内核开销，序号中断时不归属任何任务。", 13));
        }
        body.Children.Add(Wrap("直接在本页接收串口或 RTT 数据。无线模式仅支持查看任务，实时记录调度请用 USB 直连。", 13, Blue));
        await Dialog("接入说明", Sized(body, 402));
    }

    FrameworkElement RtosHeader(RtosReader reader)
    {
        bool running = reader.Running;
        var title = H(8, T(reader.Trace ? "RTOS Trace" : "FreeRTOS 任务", 17, true),
            Badge(running ? reader.Demo == null ? "监听中" : "模拟" : reader.Capture?.IsArchive == true ? "离线" :
                reader.HasData ? "已停止" : "待采集", running ? Green : Blue, Bg, true));
        var input = Select("RTOS 数据来源", [reader.Trace ? "LY-Link 有线" : "LY-Link 有线 / 无线", "单核示例"], reader.Source,
            i => { if (!reader.Running) reader.Source = i; Render(); }, 155);
        input.IsEnabled = !running;
        var controls = H(6, input, running
            ? Btn("停止并保留", () => RtosStop(reader), "\uE71A", "red")
            : Btn("开始接收", () => RtosStart(reader), "\uE768", "blue"),
            Allow(Btn("", () => RtosClear(reader), "\uE74D", "flat", "清空本页记录"), !running && reader.Capture != null),
            Btn("", () => RtosHelp(reader.Trace), "\uE897", "flat", "查看接入说明"));
        var info = V(7, tight ? V(8, title, controls) : Between(title, controls));
        if (reader.Origin.Length > 0)
            info.Children.Add(Wrap("记录来源  " + reader.Origin + (reader.Running ? "   ·   仅接收" : ""), 12));
        if (reader.Status != "") info.Children.Add(Wrap(reader.Status, 13, Blue));
        if (!running && reader.Source == 0 && !RtosConnected(reader))
            info.Children.Add(Wrap(reader.Trace ? "在顶部连接有线 LY-Link 后，直接开始接收。" : "在顶部连接 LY-Link 即可接收任务列表，支持已连接的无线设备。", 13));
        return Panel(info, 13);
    }

    FrameworkElement RtosIntro(RtosReader reader)
    {
        var intro = V(10, Center(I(reader.Trace ? "\uE9D9" : "\uE8FD", 34, Blue)),
            Center(T(reader.Trace ? "从两次任务切入读出调度区间" : "查看完整快照中的任务状态", 18, true)),
            Center(Wrap(reader.Trace ? "通过 @LY1,E 接收任务切换事件。可在停止后缩放、测量和筛选记录。" :
                "通过 @LY1,B 和 @LY1,T 接收任务列表，按任务 ID 区分同名任务。", 13)),
            Center(H(9, Btn("运行单核示例", () => RtosStart(reader, true), "\uE768"), Link("查看协议", () => RtosHelp(reader.Trace)))));
        return Panel(intro, tall ? 40 : 24);
    }

    TextBox RtosFilter(RtosReader reader, Action update)
    {
        var filter = new TextBox { Text = reader.Filter, MaxLength = 32, PlaceholderText = "名称或 #ID", Width = tight ? 138 : 168 };
        AutomationProperties.SetName(filter, "筛选任务名称或任务 ID");
        filter.TextChanged += (_, _) =>
        {
            if (!RtosCurrent(reader)) return;
            reader.Filter = filter.Text;
            reader.ListIndex = 0;
            update();
        };
        return filter;
    }

    static bool RtosMatches(string query, uint id, string name)
    {
        query = query.Trim();
        return query.StartsWith('#') ? query == $"#{id}" :
            name.Contains(query, StringComparison.OrdinalIgnoreCase) || query == id.ToString();
    }
}
