using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkLogicSettings logicSettings = new();
    private LogicPlan logicPlan = LyLinkLogic.DefaultPlan(LogicKind.Uart);
    private LogicCapture? logicWave;
    private LogicReport? logicReport;
    private LogicFrame[] logicMatches = [];
    private readonly HashSet<string> logicHiddenBuses = [];
    private LogicViewport logicView;
    private CancellationTokenSource? logicCancel;
    private LyLinkLogicProgress logicProgress = new("", 0);
    private bool LogicRunning => logicCancel != null;
    private bool LogicHasData => logicWave != null;
    private bool LogicIdle => !disposed && !busy && !modal && !Tracing && !FlashRunning && !LogicRunning;
    private bool logicDirty, logicErrors;
    private int logicAcquisition;
    private bool logicLive;
    private LyLinkLogicSlice? logicPreview;
    private string logicSummary = "";
    private static readonly string[] LogicAcquisitions = ["单次采集", "连续循环", "实时流式"];
    private static bool LogicExtended(Connection? link) =>
        link != null && LyLinkFirmware.ParseVersion(link.Version) is { Major: 1 } v && v >= new Version(1, 4, 97);
    private int logicActive, logicRow, logicPin;
    private long logicA, logicB;
    private string logicSource = "", logicQuery = "", logicDraft = "", logicNote = "";
    private const int LogicRows = 8;
    private static readonly string[] LogicModes = ["UART", "SPI", "I²C", "Modbus RTU"];
    private static readonly string[] LogicTriggers = ["忽略", "上升沿", "下降沿", "任意边沿", "高电平", "低电平"];
    private static string LogicPinLabel(int i) => $"CH{i}  {LyLinkLogic.Pin(i)}";
    private LogicKind LogicMode => logicPlan.Buses[0].Kind;
    private void CancelLogic() => logicCancel?.Cancel();

    private async Task LogicWork(string phase, Func<CancellationToken, Task> action, bool hardware = false)
    {
        if (!LogicIdle) return;
        if (hardware && !MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用调试或烧录接口。"); return; }
        using var stop = new CancellationTokenSource();
        logicCancel = stop;
        busy = true;
        error = logicNote = "";
        logicProgress = new(phase, 0);
        try
        {
            Render();
            await polling;
            if (disposed) return;
            stop.Token.ThrowIfCancellationRequested();
            await action(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            logicNote = logicLive ? "已停止，保留最后完成的波形。请核对引脚恢复情况。 " + logicSummary :
                phase + (hardware ? "已取消，请核对调试与串口引脚是否恢复。" : "已取消，保留原波形。");
        }
        catch (Exception ex)
        {
            if (!disposed)
            {
                error = phase + "失败 · " + ex.Message;
                Log("逻辑分析", error);
                if (hardware && ex is IOException) End(error, true);
                else if (hardware) logicNote = "采集未完成，请核对调试和串口引脚状态。";
            }
        }
        finally
        {
            if (hardware) MainWindow.FlashLease.Release();
            logicLive = false;
            logicPreview = null;
            logicCancel = null;
            busy = false;
            if (!disposed) { StateChanged?.Invoke(); Render(); }
        }
    }

    private void ApplyLogic(LogicCapture data, LogicReport report, string source, bool dirty)
    {
        logicSummary = "";
        logicFindFrom = 0;
        logicWave = data;
        logicSource = source;
        logicDirty = dirty;
        logicView = new(0, data.Count);
        logicA = data.TriggerSample ?? data.Count / 4;
        logicB = Math.Min(data.Count - 1, logicA + Math.Max(1, data.Count / 4));
        logicActive = logicPin = 0;
        SetLogicReport(report);
        Log("逻辑分析", $"{source} · {data.Rate:N0} Hz · {data.Count:N0} 点");
    }

    private void SetLogicReport(LogicReport report)
    {
        logicReport = report;
        logicPlan = report.Plan;
        logicMatches = report.Frames;
        logicHiddenBuses.Clear();
        logicRow = 0;
        logicErrors = false;
        logicQuery = logicDraft = "";
    }

    private async Task<bool> ReplaceLogic() => !logicDirty ||
        await Dialog("替换未保存的实机波形", Wrap("当前实机波形尚未保存为 DSL。继续后，新波形将替换它。"), "继续");

    private async void ShowLogicExample()
    {
        if (!LogicIdle || !await ReplaceLogic() || !LogicIdle) return;
        var kind = LogicMode;
        var wave = LyLinkLogic.Example(kind);
        var plan = logicPlan.Buses.Select(b => b.Kind).Distinct().Count() > 1 ? logicPlan : LyLinkLogic.DefaultPlan(kind);
        ApplyLogic(wave, new LogicReport(wave, plan, []).Decode(), "模拟 · " + LogicModes[(int)kind], false);
        error = logicNote = "";
        StateChanged?.Invoke();
        Render();
    }

    private string LogicBlocker() => session == null ? "在顶部连接 LY-Link 后可采集实机信号。" :
        PortBusy ? "请先断开占用 LY-Link 的串口会话。" :
        listening ? "请先停止 UART / RTT 数据监听。" :
        Tracing || FlashRunning ? "请先结束变量追踪或烧录任务。" :
        Meter?.Tripped == true ? "请先检查过流保护状态。" : "";

    private async void StartLogic()
    {
        if (!LogicIdle || session is not { } device || page != 11) return;
        if (LogicBlocker().Length != 0) { Warn(LogicBlocker()); return; }
        int acquisition = logicAcquisition;
        bool stream = acquisition == 2;
        bool extended = LogicExtended(device);
        if ((stream || logicSettings.Pattern != null || logicSettings.Depth > 262144) &&
            (!extended || LyLinkRoute.From(radio) is not { CanSend: true, Mac: null }))
        {
            Warn("实时流式、高级硬件触发和深度超过 256K 时，请使用本地 USB 直连和可识别的 1.4.97 或更新的 1.x 固件。也可以使用 256K 以内的普通采集。");
            return;
        }
        var settings = logicSettings with { ExtendedDepth = extended };
        var plan = logicPlan;
        var route = LyLinkRoute.From(radio);
        var body = V(10, T("LY-Link · " + device.Hid.Serial, 15, true), Wrap(stream ? $"连续读取最近 {settings.Depth:N0} 点，采样率 {LyLinkLogicPlot.Hz(settings.Rate)}。此模式不使用触发条件。" : LogicSummary(settings)),
            Wrap("采集将临时占用 LY-Link 的 DIO、CLK、RX、TX 引脚。请先停止外部调试和串口通信，并核对信号接线与共地。", 14, Gold),
            Wrap("任务结束或取消时会请求恢复 SWD 与 UART1。断线后请检查引脚状态。"));
        if (acquisition != 0) body.Children.Add(Wrap(stream ?
            "缓冲溢出后从新片段重新记录，停止时保留最后一个窗口。" :
            "各轮独立采集，存在空档。每轮完成后替换前一轮，停止时仅保留最后完成的一轮。", 13, Blue));
        if (logicDirty) body.Children.Add(Wrap("新波形将替换尚未保存的实机波形。", 13, Gold));
        if (!await Dialog("确认" + LogicAcquisitions[acquisition], body, "开始采集") || !LogicIdle || session != device || page != 11) return;
        await LogicWork("采集", async token =>
        {
            if (device != session || route != LyLinkRoute.From(radio) || LogicBlocker().Length != 0)
                throw new InvalidOperationException("LY-Link 或链路状态已变化，请核对后重试。");
            var job = logicCancel;
            var ui = DispatcherQueue;
            logicLive = acquisition != 0;
            if (logicLive)
            {
                logicSummary = "等待设备开始采样";
                Render();
            }
            var progress = new Progress<LyLinkLogicProgress>(value =>
            {
                if (disposed || job != logicCancel) return;
                logicProgress = value;
                if (page == 11) foreach (var update in refresh) update();
            });
            InvalidateDebug("逻辑采集切换了 LY-Link 引脚，请重新检测调试接口。");
            if (stream)
            {
                // At most one preview can be queued while the UI thread is busy.
                int pending = 0;
                string Detail(LyLinkLogicSlice slice) => $"采样率 {LyLinkLogicPlot.Hz(slice.Wave.Rate)}   ·   已接收 {slice.Received:N0} 点" +
                    $"   ·   缓冲 {slice.BufferPercent}%   ·   溢出计数 {slice.OverflowCount:N0}" +
                    (slice.OverflowCount != 0 ? "，只保留最后一段" : "");
                void Preview(LyLinkLogicSlice snap)
                {
                    if (Interlocked.Exchange(ref pending, 1) != 0) return;
                    ui.TryEnqueue(() =>
                    {
                        Interlocked.Exchange(ref pending, 0);
                        if (disposed || job != logicCancel || token.IsCancellationRequested) return;
                        logicPreview = snap;
                        logicSummary = Detail(snap);
                        if (page == 11) foreach (var update in refresh) update();
                    });
                }
                LyLinkLogicSlice? output;
                try
                {
                    output = await Task.Run(() => device.Client.StreamLogic(settings.Rate, settings.Depth, Preview, token), token);
                }
                catch (Exception) when (logicPreview != null && !disposed && device == session)
                {
                    // Keep the last complete preview on a cable loss. Never join it to a later stream.
                    var prior = logicPreview.Wave;
                    var decoded = await Task.Run(() => new LogicReport(prior, plan, []).Decode());
                    if (!disposed && device == session)
                        ApplyLogic(prior, decoded, "采集中断前的最后预览 · " + device.Hid.Serial, true);
                    throw;
                }
                if (disposed || device != session) return;
                if (output == null) logicNote = "已停止，没有完整数据。保留原波形。";
                else
                {
                    var report = await Task.Run(() => new LogicReport(output.Wave, plan, []).Decode());
                    if (disposed || device != session) return;
                    ApplyLogic(output.Wave, report, "实机流式 · " + device.Hid.Serial, true);
                    logicNote = Detail(output) + "。已请求恢复引脚。";
                }
            }
            else
            {
                int round = 0;
                do
                {
                    if (device != session || disposed || PortBusy) return;
                    token.ThrowIfCancellationRequested();
                    var captured = await Task.Run(() => device.Client.CaptureLogic(settings, progress, token), token);
                    if (disposed || device != session) return;
                    var report = await Task.Run(() => new LogicReport(captured.Wave, plan, []).Decode());
                    if (disposed || device != session) return;
                    round++;
                    ApplyLogic(captured.Wave, report, $"实机 · {device.Hid.Serial} · {captured.Encoding} · {captured.TransferBytes:N0} B", true);
                    logicSummary = $"第 {round} 轮 · 请求 {settings.Depth:N0} 点 · 实收 {captured.Wave.Count:N0} 点" +
                        $" · {LyLinkLogicPlot.Hz(captured.Wave.Rate)}" + (acquisition == 1 ? " · 轮次之间有空档" : "");
                    logicNote = logicSummary + "。已请求恢复引脚。";
                    if (captured.StopStatus is byte status) Log("逻辑分析", $"恢复请求回读 0x{status:X2}");
                    if (acquisition == 0) break;
                    logicPreview = new(captured.Wave, captured.Wave.Count, 0, 0);
                    if (page == 11) foreach (var update in refresh) update();
                    if (token.IsCancellationRequested) break;
                    await Task.Delay(240, token);
                } while (!disposed && device == session && route == LyLinkRoute.From(radio));
            }
            Log("逻辑分析", "已请求恢复调试和串口引脚");
            nextRadio = nextMeter = 0;
        }, true);
    }

    private async void RecodeLogic(LogicPlan plan)
    {
        if (!LogicIdle) return;
        if (logicWave is not { } wave) { logicPlan = plan; Render(); return; }
        await LogicWork("协议解码", async token =>
        {
            var report = await Task.Run(() => new LogicReport(wave, plan, []).Decode(token), token);
            token.ThrowIfCancellationRequested();
            if (!disposed) SetLogicReport(report);
        });
    }

    private async void OpenLogic()
    {
        if (!LogicIdle || XamlRoot == null || !await ReplaceLogic() || !LogicIdle) return;
        string? path = null;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".dsl");
            path = (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); }
        finally { modal = false; }
        if (path == null || !LogicIdle) return;
        var plan = logicPlan;
        await LogicWork("打开波形", async token =>
        {
            var data = await Task.Run(() => LyLinkLogic.Open(path, token), token);
            var report = await Task.Run(() => new LogicReport(data, plan, []).Decode(token), token);
            token.ThrowIfCancellationRequested();
            if (!disposed) ApplyLogic(data, report, "回放 · " + System.IO.Path.GetFileName(path), false);
        });
    }

    private async void SaveLogic(LyLinkLogicExport format)
    {
        if (!LogicIdle || logicWave is not { } wave || XamlRoot == null) return;
        var rows = logicMatches;
        var report = logicReport;
        var (title, extension) = format switch
        {
            LyLinkLogicExport.Dsl => ("逻辑波形", ".dsl"),
            LyLinkLogicExport.Vcd => ("VCD 波形", ".vcd"),
            LyLinkLogicExport.Json => ("筛选帧", ".json"),
            LyLinkLogicExport.Samples => ("采样数据", ".csv"),
            _ => ("筛选帧", ".csv")
        };
        string? path = null;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"LY-Link-{format}-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = extension };
            picker.FileTypeChoices.Add(title, new[] { extension });
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); }
        finally { modal = false; }
        if (path == null || !LogicIdle) return;
        await LogicWork("保存" + title, async token =>
        {
            await Task.Run(() => LyLinkLogic.Save(path, format, wave, report, rows, token), token);
            if (disposed) return;
            if (format == LyLinkLogicExport.Dsl) logicDirty = false;
            logicNote = "已保存" + title + " · " + System.IO.Path.GetFileName(path);
            Log("逻辑分析", logicNote);
        });
    }

    private static string LogicSummary(LyLinkLogicSettings s)
    {
        string trigger = s.Pattern?.Label ?? (!s.Triggered ? "立即采集" : string.Join(" / ", s.Triggers.Select((t, i) =>
            t == LyLinkLogicTrigger.Ignore ? "" : $"CH{i} {LogicTriggers[(int)t]}").Where(label => label != "")) +
            $" · 预触发 {s.PreTrigger}% · 超时 {s.TimeoutMs / 1000d:0.###} s");
        return $"{LyLinkLogicPlot.Hz(s.Rate)}  ·  {s.Depth:N0} 点  ·  {LogicPulse.Duration(s.Depth, s.Rate)}  ·  {trigger}";
    }

    private static TextBox LogicNumber(string title, int value) => new()
    {
        Header = title, Text = value.ToString(), MaxLength = 9, FontFamily = new("Consolas")
    };

    private async void EditLogicSettings()
    {
        if (!LogicIdle) return;
        var s = logicSettings;
        var rate = LogicNumber("采样率 / Hz", s.Rate);
        var depth = LogicNumber("每通道样点", s.Depth);
        var pre = LogicNumber("预触发 / %", s.PreTrigger);
        var timeout = LogicNumber("触发超时 / ms", s.TimeoutMs);
        var triggers = s.Triggers.Select((t, i) =>
            V(4, Small(LogicPinLabel(i)), Fill(Select(LogicPinLabel(i), LogicTriggers, (int)t, _ => { })))).ToArray();
        var span = T("", 13, true, Blue);
        void Duration(object? sender, TextChangedEventArgs? e)
        {
            span.Text = int.TryParse(rate.Text, out int hz) && hz is >= 10_000 and <= 20_000_000 &&
                int.TryParse(depth.Text, out int count) && count is >= 256 and <= LyLinkLogic.WindowLimit
                ? "预计时长  " + LogicPulse.Duration(count, hz) : "请检查采样率与样点数";
        }
        rate.TextChanged += Duration;
        depth.TextChanged += Duration;
        Duration(null, null);
        var body = Sized(V(10, H(12, Sized(rate, 183), Sized(depth, 183)),
            Wrap("10 kHz – 20 MHz  ·  256 至 786432 点。超过 262144 点需新版固件。", 13),
            H(4, Link("64K", () => depth.Text = "65536"), Link("256K", () => depth.Text = "262144"),
                Link("512K", () => depth.Text = "524288"), Link("768K", () => depth.Text = "786432")),
            span, Rule(), T("普通触发 · 应用后取消高级触发", 14, true),
            H(12, Sized(triggers[0], 183), Sized(triggers[1], 183)), H(12, Sized(triggers[2], 183), Sized(triggers[3], 183)),
            H(12, Sized(pre, 183), Sized(timeout, 183)), Wrap("0–90%  ·  100–15000 ms。四路全部忽略时立即采集。", 13)), 380);
        if (!await Dialog("采集与触发设置", new ScrollViewer { MaxHeight = 388, Content = body }, "应用设置")) return;
        if (!int.TryParse(rate.Text, out int r) || r is < 10_000 or > 20_000_000 ||
            !int.TryParse(depth.Text, out int d) || d is < 256 or > LyLinkLogic.WindowLimit ||
            !int.TryParse(pre.Text, out int p) || p is < 0 or > 90 ||
            !int.TryParse(timeout.Text, out int ms) || ms is < 100 or > 15_000)
        { Warn("参数超出范围，已保留原采集设置。"); return; }
        LyLinkLogicTrigger Trigger(int id) => (LyLinkLogicTrigger)((ComboBox)triggers[id].Children[1]).SelectedIndex;
        logicSettings = new(r, d, p, ms, Trigger(0), Trigger(1), Trigger(2), Trigger(3));
        error = "";
        Render();
    }
}
