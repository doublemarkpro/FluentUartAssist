using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkMcuFlashRange mcuRange = LyLinkMcuFlashRange.Entire(LyLinkFlashChip.STM32F103RC);
    private LyLinkMcuFlash? mcuSnapshot;
    private FlashBlock[]? mcuSamples;
    private int mcuStepIndex = 2;
    private int McuBlockSize => 2048 << mcuStepIndex;
    private LyLinkMcuFlashComparison? mcuComparison;
    private CancellationTokenSource? mcuStop;
    private bool mcuReal;
    private int mcuCursor, mcuDone;
    private string mcuStatus = "", mcuJob = "", mcuReferencePath = "";

    public bool McuFlashRunning => mcuStop != null;
    public bool McuFlashHasData => mcuSnapshot != null || mcuSamples != null;
    private bool McuIdle => !busy && !disposed && !modal && !McuFlashRunning && !FlashRunning && page == 8;
    private void CancelMcuFlash() => mcuStop?.Cancel();

    private string McuFlashBlocker()
    {
        if (Tracing) return "请先停止变量追踪，再读取 Flash。";
        if (!mcuReal) return "";
        if (session == null) return "请先连接 LY-Link，再到「调试接口」识别目标。";
        if (listening) return "请先停止 UART / RTT 数据监听，释放调试接口。";
        if (Meter?.Tripped == true) return "已触发过流保护，请检查目标供电。";
        if (mcu == null) return "请先在「调试接口」识别 MCU 并核对型号。";
        if (LyLinkRoute.From(radio) is not { CanSend: true } ||
            radio is { State: LyLinkWirelessState.Connected, PeerTarget: false })
            return "目标链路未就绪，请核对无线从机与 SWD 接线。";
        return "";
    }

    private void ClearMcuSnapshot()
    {
        mcuSamples = null;
        mcuSnapshot = null;
        mcuComparison = null;
        mcuStatus = mcuReferencePath = "";
        mcuCursor = 0;
    }

    private async void ChangeMcuMode(LyLinkFlashChip chip, bool real)
    {
        if (!McuIdle) { Render(); return; }
        if (mcuRange.Chip == chip && mcuReal == real) return;
        if (McuFlashHasData && !await Dialog("切换读取目标",
            Wrap("切换后将清除上次快照和比较结果。如需保留，请先导出备份。"), "切换"))
        {
            Render();
            return;
        }
        if (!McuIdle) return;
        if (chip != mcuRange.Chip) mcuRange = LyLinkMcuFlashRange.Entire(chip);
        mcuReal = real;
        ClearMcuSnapshot();
        error = "";
        Render();
    }

    private void ChangeMcuRange(LyLinkMcuFlashRange range)
    {
        if (!McuIdle || range.Chip != mcuRange.Chip) { Render(); return; }
        mcuRange = range;
        error = mcuStatus = "";
        Render();
    }

    private static TextBox McuAddressInput(string title, int address) => new()
    {
        Header = title, Text = $"0x{address:X8}", MaxLength = 12, FontFamily = new("Consolas")
    };

    private async void CustomMcuRange()
    {
        if (!McuIdle) return;
        var start = McuAddressInput("起始地址", mcuRange.Address);
        var end = McuAddressInput("末地址（含）", mcuRange.End - 1);
        var all = LyLinkMcuFlashRange.Entire(mcuRange.Chip);
        var check = Wrap("", 13);
        void Validate()
        {
            try
            {
                var selection = LyLinkMcuFlashRange.Parse(all.Chip, start.Text, end.Text);
                check.Text = $"读取 {selection.Length:N0} 字节";
                check.Foreground = B(Blue);
            }
            catch (InvalidDataException ex) { check.Text = ex.Message; check.Foreground = B(Red); }
        }
        start.TextChanging += (_, _) => Validate();
        end.TextChanging += (_, _) => Validate();
        Validate();
        if (!await Dialog("自定义读取范围", Sized(V(10, Small($"{all.Chip}   ·   十六进制"),
            Mono(Bounds(all.Address, all.End)), start, end, check), 350), "应用")) return;
        try { ChangeMcuRange(LyLinkMcuFlashRange.Parse(all.Chip, start.Text, end.Text)); }
        catch (InvalidDataException ex) { Warn(ex.Message); }
    }

    private async void JumpMcuAddress()
    {
        if (!McuIdle || mcuSnapshot is not { } snapshot) return;
        var range = snapshot.Range;
        var input = McuAddressInput("十六进制地址", mcuCursor);
        if (!await Dialog("跳转到快照地址", Sized(V(10, Mono(Bounds(range.Address, range.End)), input), 325), "定位")) return;
        int address;
        try { address = FirmwareFile.ParseAddress(input.Text); }
        catch (InvalidDataException) { Warn("请输入有效的十六进制地址。"); return; }
        if (address < range.Address || address >= range.End) { Warn("该地址不在当前快照中。"); return; }
        SelectMcuAddress(snapshot, address);
    }

    private void SelectMcuAddress(LyLinkMcuFlash snapshot, int address)
    {
        if (!McuIdle || mcuSnapshot != snapshot) return;
        mcuCursor = address;
        error = "";
        Render();
    }

    private async Task McuJob(string job, Func<CancellationToken, Task> work, bool exclusive = false)
    {
        if (!McuIdle) return;
        if (exclusive && !MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用烧录工具。"); return; }
        using var stop = new CancellationTokenSource();
        mcuStop = stop;
        busy = true;
        mcuJob = job;
        mcuDone = 0;
        error = mcuStatus = "";
        try
        {
            Render();
            await polling;
            if (disposed) return;
            stop.Token.ThrowIfCancellationRequested();
            await work(stop.Token);
            if (!disposed && mcuStatus.Length > 0) Log("MCU Flash", mcuStatus);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            mcuStatus = $"{job}已取消，原数据保持不变。";
        }
        catch (Exception ex)
        {
            if (disposed) return;
            if (exclusive) InvalidateDebug("Flash 读取中断，请重新识别目标。");
            error = $"{job}失败。{ex.Message}";
            if (mcuSnapshot != null) mcuStatus = "未替换数据，仍显示上一次的快照和比较结果。";
            Log("MCU Flash", error);
        }
        finally
        {
            if (exclusive) MainWindow.FlashLease.Release();
            mcuStop = null;
            busy = false;
            nextMeter = nextRadio = 0;
            if (!disposed) Render();
        }
    }

    private async void StartMcuFlashRead(bool example = false, bool sample = false)
    {
        if (!McuIdle || (example && mcuReal)) return;
        if (McuFlashBlocker() is { Length: > 0 } issue) { Warn(issue); return; }
        var range = mcuRange;
        bool real = mcuReal;
        var parts = sample ? LyLinkFlashSurvey.Samples(range, McuBlockSize) : [range];
        int actual = parts.Sum(p => p.Length);
        var c = session;
        var expected = mcu;
        var route = LyLinkRoute.From(radio);
        int revision = targetRevision, clock = speed;
        bool? powered = Meter?.Powered;
        var simulated = flashMemory?.Chip == range.Chip ? flashMemory : null;
        await McuJob(sample ? "占用抽样" : real ? "实机读取" : "模拟读取", async token =>
        {
            var dispatcher = DispatcherQueue;
            var owner = mcuStop;
            int previous = -1;
            void Report(int count)
            {
                int percent = count * 100 / range.Length;
                if (percent == previous) return;
                previous = percent;
                dispatcher.TryEnqueue(() =>
                {
                    if (disposed || mcuStop != owner) return;
                    mcuDone = count;
                    if (page == 8) foreach (var update in refresh) update();
                });
            }

            LyLinkMcuFlash? result;
            FlashBlock[]? sampled = null;
            if (real)
            {
                if (c == null || expected == null || c != session || revision != targetRevision || route != LyLinkRoute.From(radio)
                    || McuFlashBlocker().Length != 0 || Meter?.Powered != powered)
                    throw new InvalidOperationException("目标状态变化，请重新识别。");
                if (!await Dialog("只读访问目标 Flash", Sized(V(10,
                    T($"{range.Chip}   ·   {(sample ? "按块抽样" : "完整读取")} {FlashSize(actual)}", 16, true), Mono(Bounds(range.Address, range.End)),
                    Wrap($"调试器 {c.Hid.Serial}  ·  {RouteName}\n目标报告 {expected.Model}  ·  SWD {clock / 1000} kHz"),
                    Wrap("请退出其他调试器。读取会占用调试总线，可能影响 RTT。不会停核、复位或擦写目标。采样期间请避免目标更新 Flash。", 13, Gold)),
                    405), "开始读取")) return;
                void Guard()
                {
                    token.ThrowIfCancellationRequested();
                    if (disposed || c != session || revision != targetRevision) throw new IOException("原连接已失效。");
                    var status = c.Client.ReadWireless();
                    if (LyLinkRoute.From(status) != route || status.State == LyLinkWirelessState.Connected && !status.PeerTarget)
                        throw new IOException("无线目标链路已改变。");
                    if (c.HasMeter)
                    {
                        var power = c.Client.ReadMeter();
                        if (power.Tripped || power.Powered != powered) throw new IOException("目标供电状态已变化。");
                    }
                }
                result = await Task.Run(() =>
                {
                    Guard();
                    using var usb = LyLinkDapUsb.Open(c.Hid.Serial, 1800);
                    if (c.Client.ReadTargetInfo() != expected) throw new IOException("调试器报告的 MCU 已改变。");
                    if (sample)
                    {
                        sampled = LyLinkMcuFlashReader.ReadParts(parts, usb, expected, clock, Guard, token);
                        return null;
                    }
                    return LyLinkMcuFlashReader.Read(range, usb, expected, clock, Guard, token, Report);
                }, token);
            }
            else
            {
                result = await Task.Run(() =>
                {
                    if (sample)
                    {
                        var memory = simulated ?? new(range.Chip);
                        sampled = parts.Select(r => new FlashBlock(r.Address, LyLinkMcuFlashReader.Simulate(r, memory, token).ToBin())).ToArray();
                        return null;
                    }
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    return LyLinkMcuFlashReader.Simulate(range, simulated ?? new(range.Chip), token, count =>
                    {
                        // Pace the example only. The real transport never waits on display updates.
                        int delay = 850 * count / range.Length - (int)watch.ElapsedMilliseconds;
                        if (delay > 0) token.WaitHandle.WaitOne(delay);
                        Report(count);
                    });
                }, token);
            }
            token.ThrowIfCancellationRequested();
            if (disposed) return;
            ClearMcuSnapshot();
            if (result == null)
            {
                mcuSamples = sampled;
                mcuStatus = $"已抽样 {actual:N0} B。点击色块完整读取，抽样结果不能用于备份或判断空片。";
                return;
            }
            LyLinkMcuFlashComparison? comparison = null;
            if (example)
            {
                var reference = result.ToBin();
                foreach (var offset in new[] { 5, 19, 2048, 16385, 65537 }.Where(i => i < reference.Length).DefaultIfEmpty(0))
                    reference[offset] ^= 0x33;
                comparison = result.Compare(LyLinkFlashImage.Parse("Demo.bin", reference, $"{range.Address:X8}"));
            }
            mcuSnapshot = result;
            mcuComparison = comparison;
            mcuReferencePath = "";
            mcuCursor = comparison?.First ?? range.Address;
            mcuStatus = $"{result.Source}  ·  已读取 {result.Range.Length:N0} B  ·  CRC32  {result.Crc32:X8}";
        }, real);
    }

    private async void CompareMcuFile()
    {
        if (!McuIdle || XamlRoot == null || mcuSnapshot is not { } snapshot) return;
        string? file;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (string ext in new[] { ".bin", ".hex", ".ihex", ".elf", ".axf" }) picker.FileTypeFilter.Add(ext);
            file = (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); return; }
        finally { modal = false; }
        if (file == null || !McuIdle || snapshot != mcuSnapshot) return;
        string address = "";
        if (file.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            var input = McuAddressInput("BIN 文件首字节地址（十六进制）", snapshot.Range.Address);
            if (!await Dialog("设置比较基址", Sized(V(12, Wrap(Path.GetFileName(file)), input,
                Small($"快照   {Bounds(snapshot.Range.Address, snapshot.Range.End)}")), 360), "比较")) return;
            address = input.Text;
        }
        await CompareMcuReference(snapshot, () => LyLinkFlashImage.Load(file, address), file);
    }

    private async void CompareMcuImage()
    {
        if (!McuIdle || mcuSnapshot is not { } snapshot) return;
        if (flashPlan is not { } plan || flashStale || plan.Chip != snapshot.Range.Chip || flashExample && mcuReal)
        {
            Warn("请在「在线烧录」中为同一型号准备有效固件列表。");
            return;
        }
        await CompareMcuReference(snapshot, () => plan.Image, "");
    }

    private Task CompareMcuReference(LyLinkMcuFlash snapshot, Func<LyLinkFlashImage> load, string path) =>
        McuJob("比较镜像", async token =>
        {
            var result = await Task.Run(() => snapshot.Compare(load()), token);
            token.ThrowIfCancellationRequested();
            if (disposed || mcuSnapshot != snapshot) return;
            mcuComparison = result;
            mcuReferencePath = path;
            mcuCursor = result.First ?? snapshot.Range.Address;
            mcuStatus = $"{result.Name}  ·  已比较 {result.Compared:N0} B  ·  差异 {result.Different:N0} B";
        });

    private async void ExportMcuSnapshot(bool hex)
    {
        if (!McuIdle || XamlRoot == null || mcuSnapshot is not { } snapshot) return;
        string ext = hex ? ".hex" : ".bin";
        var range = snapshot.Range;
        string? path;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"{(mcuReal ? "SWD" : "SIM")}-{range.Chip}-{range.Address:X8}-{range.Length}-{snapshot.Crc32:X8}",
                DefaultFileExtension = ext
            };
            picker.FileTypeChoices.Add(hex ? "Intel HEX" : "二进制备份", new[] { ext });
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); return; }
        finally { modal = false; }
        if (path == null || !McuIdle || snapshot != mcuSnapshot) return;
        if (!path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { Warn($"请选择 {ext} 文件。"); return; }
        if (path.Equals(mcuReferencePath, StringComparison.OrdinalIgnoreCase) || flashPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            Warn("请另选备份文件名，避免覆盖正在使用的固件。");
            return;
        }
        await McuJob("导出快照", async token =>
        {
            await snapshot.SaveAsync(path, token);
            mcuStatus = $"已导出 {Path.GetFileName(path)}  ·  原始数据 {range.Length:N0} B  ·  CRC32  {snapshot.Crc32:X8}";
        });
    }
}
