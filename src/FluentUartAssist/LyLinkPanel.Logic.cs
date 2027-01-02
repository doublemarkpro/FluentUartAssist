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
    private LogicViewport logicView;
    private CancellationTokenSource? logicCancel;
    private LyLinkLogicProgress logicProgress = new("", 0);
    private bool LogicRunning => logicCancel != null;
    private bool LogicHasData => logicWave != null;
    private bool LogicIdle => !disposed && !busy && !modal && !Tracing && !FlashRunning && !LogicRunning;
    private bool logicDirty, logicErrors;
    private int logicActive, logicRow, logicPin;
    private long logicA, logicB;
    private string logicSource = "", logicQuery = "", logicDraft = "", logicNote = "";
    private const int LogicRows = 8;
    private static readonly string[] LogicModes = ["UART", "SPI", "I²C"];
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
            logicNote = phase + "已取消，保留原波形。";
        }
        catch (Exception ex)
        {
            if (!disposed)
            {
                error = phase + "失败 · " + ex.Message;
                Log("逻辑分析", error);
                if (hardware && ex is IOException) End(error, true);
            }
        }
        finally
        {
            if (hardware) MainWindow.FlashLease.Release();
            logicCancel = null;
            busy = false;
            if (!disposed) { StateChanged?.Invoke(); Render(); }
        }
    }

    private void ApplyLogic(LogicCapture data, LogicReport report, string source, bool dirty)
    {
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
        var plan = LyLinkLogic.DefaultPlan(kind);
        ApplyLogic(wave, new LogicReport(wave, plan, []).Decode(), "模拟 · " + LogicModes[(int)kind], false);
        error = logicNote = "";
        StateChanged?.Invoke();
        Render();
    }

    private string LogicBlocker() => session == null ? "在顶部连接 LY-Link 后可采集实机信号。" :
        PortBusy ? "请先断开占用探针的串口会话。" :
        listening ? "请先停止 UART / RTT 旁路监听。" :
        Tracing || FlashRunning ? "请先结束变量追踪或烧录任务。" :
        Meter?.Tripped == true ? "请先检查过流保护状态。" : "";

    private async void StartLogic()
    {
        if (!LogicIdle || session is not { } device || page != 11) return;
        if (LogicBlocker().Length != 0) { Warn(LogicBlocker()); return; }
        var settings = logicSettings;
        var plan = logicPlan;
        var route = LyLinkRoute.From(radio);
        var body = V(10, T("LY-Link · " + device.Hid.Serial, 15, true), Wrap(LogicSummary(settings)),
            Wrap("采集将临时占用探针的 DIO、CLK、RX、TX 引脚。请先停止外部调试和串口通信，并核对信号接线与共地。", 14, Gold),
            Wrap("任务结束或取消时会请求恢复 SWD 与 UART1。断线后请检查引脚状态。"));
        if (logicDirty) body.Children.Add(Wrap("新波形将替换尚未保存的实机波形。", 13, Gold));
        if (!await Dialog("确认单次采集", body, "开始采集") || !LogicIdle || session != device || page != 11) return;
        await LogicWork("采集", async token =>
        {
            if (device != session || route != LyLinkRoute.From(radio) || LogicBlocker().Length != 0)
                throw new InvalidOperationException("探针或链路状态已变化，请核对后重试。");
            var job = logicCancel;
            var progress = new Progress<LyLinkLogicProgress>(value =>
            {
                if (disposed || job != logicCancel) return;
                logicProgress = value;
                if (page == 11) foreach (var update in refresh) update();
            });
            InvalidateDebug("逻辑采集切换了探针引脚，请重新检测调试接口。");
            var captured = await Task.Run(() => device.Client.CaptureLogic(settings, progress, token), token);
            if (disposed || device != session) return;
            var report = await Task.Run(() => new LogicReport(captured.Wave, plan, []).Decode(token), token);
            if (disposed || device != session) return;
            token.ThrowIfCancellationRequested();
            ApplyLogic(captured.Wave, report, $"实机 · {device.Hid.Serial} · {captured.Encoding} · {captured.TransferBytes:N0} B", true);
            string status = captured.StopStatus is byte raw ? $" · 0x52 回读 0x{raw:X2}" : "";
            Log("逻辑分析", "已请求恢复 SWD / UART1" + status);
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
        string trigger = !s.Triggered ? "立即采集" : string.Join(" / ", s.Triggers.Select((t, i) =>
            t == LyLinkLogicTrigger.Ignore ? "" : $"CH{i} {LogicTriggers[(int)t]}").Where(label => label != "")) +
            $" · 预触发 {s.PreTrigger}% · 超时 {s.TimeoutMs / 1000d:0.###} s";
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
                int.TryParse(depth.Text, out int count) && count is >= 256 and <= 262_144
                ? "预计时长  " + LogicPulse.Duration(count, hz) : "请检查采样率与样点数";
        }
        rate.TextChanged += Duration;
        depth.TextChanged += Duration;
        Duration(null, null);
        var body = Sized(V(10, H(12, Sized(rate, 183), Sized(depth, 183)),
            Wrap("10 kHz – 20 MHz   ·   256 – 262144 点", 13), span, Rule(), T("触发条件", 14, true),
            H(12, Sized(triggers[0], 183), Sized(triggers[1], 183)), H(12, Sized(triggers[2], 183), Sized(triggers[3], 183)),
            H(12, Sized(pre, 183), Sized(timeout, 183)), Wrap("0–90%  ·  100–15000 ms。四路全部忽略时立即采集。", 13)), 380);
        if (!await Dialog("采集与触发设置", body, "应用设置")) return;
        if (!int.TryParse(rate.Text, out int r) || r is < 10_000 or > 20_000_000 ||
            !int.TryParse(depth.Text, out int d) || d is < 256 or > 262_144 ||
            !int.TryParse(pre.Text, out int p) || p is < 0 or > 90 ||
            !int.TryParse(timeout.Text, out int ms) || ms is < 100 or > 15_000)
        { Warn("参数超出范围，已保留原采集设置。"); return; }
        LyLinkLogicTrigger Trigger(int id) => (LyLinkLogicTrigger)((ComboBox)triggers[id].Children[1]).SelectedIndex;
        logicSettings = new(r, d, p, ms, Trigger(0), Trigger(1), Trigger(2), Trigger(3));
        error = "";
        Render();
    }
}
