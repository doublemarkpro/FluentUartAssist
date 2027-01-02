using System.Diagnostics;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkFlashChip flashChip;
    private LyLinkFlashPlan? flashPlan;
    private LyLinkSimFlash? flashMemory;
    private CancellationTokenSource? flashStop;
    private readonly DispatcherTimer flashDisplay = new() { Interval = TimeSpan.FromMilliseconds(75) };
    private LyLinkFlashProgress? flashUpdate;
    private bool flashReal, flashExample, flashVerify, flashFailed;
    private string flashResult = "", flashIssue = "";
    private LyLinkSectorResult[] flashResults = [];
    public bool FlashRunning => flashStop != null;

    private void ResetFlashStatus()
    {
        flashResults = [];
        flashResult = "";
        flashFailed = flashVerify = false;
        flashUpdate = null;
    }

    private async Task<bool> ConfirmFlash(LyLinkFlashPlan plan, Connection c, LyLinkTargetInfo chip, bool verify)
    {
        var files = string.Join("\n", flashFiles.Select((file, i) =>
            $"#{i + 1} {file.Name}  ·  {FlashSummary(file)}\n{ImageRanges(file)}"));
        var ranges = verify ? "" : SectorRanges(plan);
        var summary = new ScrollViewer { MaxHeight = 118, Content = FlashText(files) };
        var body = V(9, T($"{plan.Chip}  ·  {plan.Capacity / 1024} KiB", 17, true),
            Wrap($"调试器 {c.Hid.Serial}  ·  {RouteName}\n目标报告 {chip.Model}  ·  SWD {speed / 1000} kHz"),
            Rule(), T($"{flashFiles.Count} 个文件  ·  {plan.DataBytes:N0} B", 14, true), summary,
            Small(flashFiles.Count == 1 ? "文件 SHA-256" : "组合镜像 SHA-256"), FlashText(plan.Image.Digest, 12),
            T(verify ? "只比较镜像数据，跳过空洞" :
                $"擦除 {FlashSize(plan.EraseBytes)}  ·  保留并写回 {FlashSize(plan.PreserveBytes)}", 14, true),
            verify ? new Grid() : new ScrollViewer { MaxHeight = 74, Content = FlashText(ranges) },
            Wrap(verify ? "按字对齐读取 Flash，不停核、不擦写。请退出其他调试器。" :
                "将停止内核并逐区擦除、写入和校验。尝试保留同区其他数据，掉电或取消可能造成数据丢失。完成后请手动复位。", 13, Gold));
        if (verify) return await Dialog("只读校验实机",
            Sized(new ScrollViewer { Content = body, MaxHeight = 410 }, 420), "开始校验");
        body.Children.Add(Wrap(plan.Chip == LyLinkFlashChip.STM32F103RC
            ? "请确认 HSI 已就绪，停核后看门狗不会触发复位。"
            : "请确认 HCLK 至少为 1 MHz，停核后看门狗不会触发复位。", 13));
        var acknowledge = new CheckBox { Content = "已核对板卡型号、供电、时钟和看门狗，并已备份" };
        body.Children.Add(acknowledge);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "确认烧录目标 MCU", RequestedTheme = ActualTheme,
            Content = Sized(new ScrollViewer { Content = body, MaxHeight = 436 }, 440),
            CloseButtonText = "取消", PrimaryButtonText = "擦除并写入", IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Close
        };
        acknowledge.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        acknowledge.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        modal = true;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary && acknowledge.IsChecked == true; }
        finally { modal = false; }
    }

    private void DisplayFlash(object? sender, object args)
    {
        if (disposed || !visible || page != 7) return;
        foreach (var update in refresh) update();
    }

    private string FlashBlocker()
    {
        if (flashStale) return "文件重载失败。请重新加载列表，或清空后重新添加。";
        if (Tracing) return "请先停止变量追踪。";
        if (!flashReal) return "";
        if (flashExample) return "内置示例仅供模拟。";
        if (session == null) return "请先在顶部连接 LY-Link，然后在「调试接口」识别目标。";
        if (listening) return "请先停止 UART / RTT 数据监听。";
        if (Meter?.Tripped == true) return "过流保护已触发，请检查目标供电。";
        if (mcu == null) return "尚未识别 MCU，请在「调试接口」识别目标并核对型号。";
        if (LyLinkRoute.From(radio) is not { CanSend: true } || radio is { State: LyLinkWirelessState.Connected, PeerTarget: false })
            return "目标链路未就绪，请检查无线从机与 SWD 接线。";
        return "";
    }

    private async void StartFlash(bool verify)
    {
        if (!FlashIdle || page != 7 || flashPlan is not { } plan) return;
        if (FlashBlocker() is { Length: > 0 } issue) { Warn(issue); return; }
        var c = session;
        var expected = mcu;
        var route = LyLinkRoute.From(radio);
        var clock = speed;
        bool real = flashReal;
        if (real && !MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用烧录工具。"); return; }
        bool? powered = Meter?.Powered;
        int revision = targetRevision;
        ResetFlashStatus();
        error = "";
        busy = true;
        flashVerify = verify;
        var stop = flashStop = new();
        var token = stop.Token;
        LyLinkDapUsb? usb = null;
        LyLinkFlashSession? job = null;
        var elapsed = Stopwatch.StartNew();
        string mode = real ? "实机" : "模拟";
        string run = verify ? "只校验" : "烧录";
        flashDisplay.Tick += DisplayFlash;
        flashDisplay.Start();
        try
        {
            Render();
            await polling;
            if (disposed || !ReferenceEquals(plan, flashPlan)) return;
            if (real)
            {
                if (c == null || c != session || expected == null || revision != targetRevision || flashExample ||
                    route is not { CanSend: true } || FlashBlocker().Length > 0)
                    throw new InvalidOperationException("目标状态变化，请重新识别。");
                void Guard()
                {
                    if (disposed || c != session) throw new IOException("控制连接已断开。");
                    var actual = c.Client.ReadWireless();
                    if (LyLinkRoute.From(actual) != route || actual.State == LyLinkWirelessState.Connected && !actual.PeerTarget)
                        throw new IOException("当前目标连接已变化。");
                    if (c.HasMeter)
                    {
                        var power = c.Client.ReadMeter();
                        if (power.Tripped || power.Powered != powered) throw new IOException("目标供电状态发生变化。");
                    }
                }
                job = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    usb = LyLinkDapUsb.Open(c.Hid.Serial, 1800);
                    Guard();
                    if (c.Client.ReadTargetInfo() != expected) throw new IOException("调试器报告的 MCU 已变化，请重新识别。");
                    return LyLinkFlashSession.Open(plan, verify, usb, expected, clock, Guard, token);
                });
                token.ThrowIfCancellationRequested();
                if (!await ConfirmFlash(plan, c, expected, verify) || disposed || c != session || revision != targetRevision)
                {
                    flashResult = "已取消确认，未停核或擦写。";
                    return;
                }
            }
            else
            {
                flashMemory ??= new(flashChip);
                job = LyLinkFlashSession.Simulate(plan, flashMemory, verify);
            }
            elapsed.Restart();
            Log("烧录", $"{mode}{run} · {plan.Chip} · {plan.Image.Name} · {plan.DataBytes:N0} B · {plan.Image.Digest[..12]}");
            foreach (var file in flashFiles)
                Log("烧录", $"{file.Name} · 0x{file.Blocks[0].Address:X8} · {FlashSummary(file)}");
            await Task.Run(() => job.Run(token, p =>
            {
                Volatile.Write(ref flashUpdate, p);
                if (real || p.Percent == 100) return;
                // Pace the preview, without blocking the UI or limiting real transport throughput.
                int delay = p.Percent * (verify ? 9 : 36) - (int)elapsed.ElapsedMilliseconds;
                if (delay > 0) token.WaitHandle.WaitOne(delay);
            }));
            flashResult = $"{mode}{run}通过  ·  已校验 {flashUpdate?.VerifiedBytes:N0} B  ·  {elapsed.Elapsed.TotalSeconds:0.0} 秒" +
                (real && !verify ? "  ·  请手动复位" : real ? "  ·  未写入" : "  ·  未访问目标板");
            if (real && !verify && c != null && !disposed && !token.IsCancellationRequested && revision == targetRevision &&
                await Dialog("完整校验通过", Sized(V(10, T($"{plan.Chip}  ·  {c.Hid.Serial}", 15, true),
                Wrap("现在复位开发板会运行新程序，可能立即驱动外设。取消则保持原状态，稍后自行复位。", 13, Gold)), 394), "复位并运行"))
            {
                try
                {
                    await Task.Run(() =>
                    {
                        job.CheckCompletedTarget(token);
                        token.ThrowIfCancellationRequested();
                        if (session != c || disposed || revision != targetRevision) throw new IOException("连接已变化。");
                        job.Dispose(); usb!.Dispose();
                        token.ThrowIfCancellationRequested();
                        if (session != c || disposed || revision != targetRevision) throw new IOException("连接已变化。");
                        c.Client.ResetTarget();
                    });
                    flashResult = flashResult.Replace("请手动复位", "已请求复位，请确认运行状态");
                }
                catch (Exception reset)
                {
                    flashResult = flashResult.Replace("请手动复位", "未确认复位，请先检查开发板。") + reset.Message;
                }
            }
        }
        catch (Exception ex)
        {
            flashFailed = true;
            flashResult = mode + run + (ex is OperationCanceledException ? "已取消" : "失败 · " + ex.Message);
            if (job?.EraseRequested == true) flashResult += real
                ? "  ·  固件可能不完整，请保持停核，先核对原始备份和目标状态。"
                : "  ·  仅模拟内存受影响，可重新模拟烧录。";
            else if (job?.HaltRequested == true) flashResult += "  ·  目标可能已停核，请检查状态。";
        }
        finally
        {
            flashResults = job?.Results.ToArray() ?? [];
            try { await Task.Run(() => { try { job?.Dispose(); } finally { usb?.Dispose(); } }); }
            catch (Exception ex) { flashFailed = true; flashResult += " · 释放调试接口失败，" + ex.Message; }
            finally { if (real) MainWindow.FlashLease.Release(); }
            flashDisplay.Stop();
            flashDisplay.Tick -= DisplayFlash;
            if (real && (flashFailed || job?.HaltRequested == true))
                InvalidateDebug("烧录任务已结束，请核对板卡状态并重新识别目标。");
            flashStop = null;
            stop.Dispose();
            busy = false;
            nextRadio = nextMeter = 0;
            if (!disposed)
            {
                if (flashResult.Length > 0) Log("烧录", flashResult);
                Render();
            }
        }
    }
}
