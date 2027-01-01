using System.Diagnostics;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkFlashChip flashChip;
    private LyLinkFlashImage? flashImage;
    private LyLinkFlashPlan? flashPlan;
    private LyLinkSimFlash? flashMemory;
    private CancellationTokenSource? flashStop;
    private readonly DispatcherTimer flashDisplay = new() { Interval = TimeSpan.FromMilliseconds(75) };
    private LyLinkFlashProgress? flashUpdate;
    private bool flashReal, flashExample, flashVerify, flashFailed;
    private string flashResult = "", flashIssue = "", binBase = "0x08000000";
    public bool FlashRunning => flashStop != null;
    private bool IsBin => flashImage?.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) == true;
    private bool FlashIdle => !busy && !Tracing && !FlashRunning && !modal && !disposed;

    private void ResetFlashStatus()
    {
        flashResult = "";
        flashFailed = flashVerify = false;
        flashUpdate = null;
    }

    private void PlanFlash()
    {
        ResetFlashStatus();
        flashIssue = "";
        flashPlan = null;
        if (flashImage != null)
        {
            try { flashPlan = flashImage.Plan(flashChip); }
            catch (Exception ex) { flashIssue = ex.Message; }
        }
        Render();
    }

    private void SelectFlashMode(bool real)
    {
        if (!FlashIdle || flashReal == real) return;
        flashReal = real;
        if (real && flashExample) { flashImage = null; flashExample = false; }
        PlanFlash();
    }

    private void ChangeFlashChip(int index)
    {
        if (!FlashIdle) return;
        flashChip = (LyLinkFlashChip)index;
        flashMemory = null;
        PlanFlash();
    }

    private async void SetFlashBase()
    {
        if (!FlashIdle) return;
        var input = new TextBox { Text = binBase, MaxLength = 10, Header = "BIN 写入地址（十六进制）" };
        if (!await Dialog("设置基址", Sized(V(10, input, Wrap("仅用于 BIN。HEX 和 ELF 使用文件内的物理地址。")), 360), "应用")) return;
        try
        {
            int address = FirmwareFile.ParseAddress(input.Text);
            int offset = address - LyLinkFlashImage.FlashBase;
            if (offset < 0 || offset >= LyLinkFlashPlan.CapacityOf(flashChip))
                throw new InvalidDataException("地址不在所选型号的片内 Flash 范围。");
            binBase = $"0x{address:X8}";
            if (IsBin && flashImage is { } image)
                flashImage = image with { Blocks = [new(address, image.Blocks[0].Data)] };
            error = "";
            PlanFlash();
        }
        catch (Exception ex) { Warn(ex.Message); }
    }

    private async void ImportFlash()
    {
        if (!FlashIdle || XamlRoot == null) return;
        string? path = null;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (var ext in new[] { ".bin", ".hex", ".ihex", ".elf", ".axf" }) picker.FileTypeFilter.Add(ext);
            path = (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
        if (path != null && !disposed) await LoadFlash(path);
    }

    private async Task LoadFlash(string path)
    {
        if (!FlashIdle) return;
        busy = true;
        flashExample = false;
        flashImage = null;
        flashPlan = null;
        error = flashIssue = "";
        ResetFlashStatus();
        hint = "正在检查固件和加载地址…";
        Render();
        try
        {
            var address = binBase;
            var image = await Task.Run(() => LyLinkFlashImage.Load(path, address));
            if (disposed) return;
            flashImage = image;
            Log("烧录", $"导入 {image.Name} · SHA-256 {image.Digest[..12]}");
        }
        catch (Exception ex) { if (!disposed) Warn("固件导入失败 · " + ex.Message); }
        finally { busy = false; hint = ""; PlanFlash(); }
    }

    private void FlashExample()
    {
        if (!FlashIdle) return;
        flashReal = false;
        flashExample = true;
        error = "";
        // Arbitrary bytes for the in-memory model only. Never save or offer a hardware path.
        int length = flashChip == LyLinkFlashChip.STM32F103RC ? 23 * 1024 : 65 * 1024;
        var data = new byte[length];
        new Random(340).NextBytes(data);
        flashImage = LyLinkFlashImage.Parse("Demo.bin", data, "0x08004000");
        PlanFlash();
        StartFlash(false);
    }

    private static string SectorRanges(LyLinkFlashPlan plan)
    {
        var ranges = new List<string>();
        for (int i = 0; i < plan.Sectors.Length; i++)
        {
            int first = plan.Sectors[i].Address;
            while (i + 1 < plan.Sectors.Length && plan.Sectors[i].End == plan.Sectors[i + 1].Address) i++;
            ranges.Add($"0x{first:X8} – 0x{plan.Sectors[i].End - 1:X8}");
        }
        return string.Join("\n", ranges);
    }

    private async void ShowFlashRanges()
    {
        if (flashPlan is not { } plan) return;
        var details = string.Join("\n", plan.Image.Blocks.Select(b => $"0x{b.Address:X8} – 0x{b.End - 1:X8}   {b.Data.Length:N0} B"));
        var body = V(8, T("文件 SHA-256", 13, true), Wrap(plan.Image.Digest, 13),
            T("实际擦除范围", 13, true), Mono(SectorRanges(plan), 13), T("镜像数据段", 13, true),
            new TextBlock { Text = details, IsTextSelectionEnabled = true, FontSize = 13, Foreground = B(Ink) });
        await Dialog("地址详情", Sized(new ScrollViewer { Content = body, MaxHeight = 410 }, 420));
    }

    private async Task<bool> ConfirmFlash(LyLinkFlashPlan plan, Connection c, LyLinkTargetInfo chip, bool verify)
    {
        var ranges = new ScrollViewer { MaxHeight = 82, Content = Mono(SectorRanges(plan), 13, Ink) };
        var body = V(9, T($"{plan.Chip}  ·  {plan.Capacity / 1024} KiB", 17, true),
            Wrap($"探针 {c.Hid.Serial}  ·  {RouteName}\n目标报告 {chip.Model}  ·  SWD {speed / 1000} kHz"),
            Rule(), Wrap($"{plan.Image.Name}  ·  {plan.DataBytes:N0} B", 14, Ink), Wrap(plan.Image.Digest, 12),
            T(verify ? "回读范围 · 仅比较镜像数据" : $"实际擦除 {plan.EraseBytes:N0} B  ·  覆盖 {plan.Sectors.Length} 个区域", 14, true),
            ranges, Wrap(verify ? "将读取目标 Flash，不停核、不擦写。请退出其他调试器。" :
                "将停止内核并逐区擦除、写入和校验。尝试保留同区其他数据，掉电或取消可能造成数据丢失。完成后请手动复位。", 13, Gold));
        if (verify) return await Dialog("只读校验实机", Sized(body, 420), "开始校验");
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
        if (Tracing) return "请先停止变量追踪。";
        if (!flashReal) return "";
        if (flashExample) return "内置示例仅供模拟。";
        if (session == null) return "请先在顶部连接 LY-Link，然后在「调试接口」识别目标。";
        if (listening) return "请先停止 UART / RTT 旁路监听。";
        if (Meter?.Tripped == true) return "过流保护已触发，请检查目标供电。";
        if (mcu == null) return "尚未识别 MCU，请在「调试接口」识别目标并核对型号。";
        if (LyLinkRoute.From(radio) is not { CanSend: true } || radio is { State: LyLinkWirelessState.Connected, PeerTarget: false })
            return "目标链路未就绪，请检查无线从机与 SWD 接线。";
        return "";
    }

    private async void StartFlash(bool verify)
    {
        if (!FlashIdle || flashPlan is not { } plan) return;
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
            if (disposed || plan != flashPlan) return;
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
                        throw new IOException("当前目标链路已变化。");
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
                    if (c.Client.ReadTargetInfo() != expected) throw new IOException("探针报告的 MCU 已变化，请重新识别。");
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
            Log("烧录", $"{mode}{run} · {plan.Chip} · {plan.Image.Name} · {plan.DataBytes:N0} B");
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
            try { await Task.Run(() => { try { job?.Dispose(); } finally { usb?.Dispose(); } }); }
            catch (Exception ex) { flashFailed = true; flashResult += " · 释放调试接口失败，" + ex.Message; }
            finally { if (real) MainWindow.FlashLease.Release(); }
            flashDisplay.Stop();
            flashDisplay.Tick -= DisplayFlash;
            flashStop = null;
            stop.Dispose();
            busy = false;
            nextRadio = nextMeter = 0;
            if (real && (flashFailed || job?.HaltRequested == true))
                InvalidateDebug("烧录任务已结束，请核对板卡状态并重新识别目标。");
            if (!disposed)
            {
                if (flashResult.Length > 0) Log("烧录", flashResult);
                Render();
            }
        }
    }
}
