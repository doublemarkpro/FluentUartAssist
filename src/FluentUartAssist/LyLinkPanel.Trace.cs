using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private sealed record DapStatus(string Product, string Version, int Size);
    private DapStatus? dap;
    private LyLinkTargetInfo? mcu;
    private int targetRevision;
    private string debugNote = "", traceNote = "", imageName = "";
    private LyLinkElf? imageFile;
    private readonly List<LyLinkWatchVariable> watches = [];
    private readonly LyLinkSeries series = new();
    private readonly LyLinkWatchPoint?[] latest = new LyLinkWatchPoint?[8];
    private readonly ConcurrentQueue<LyLinkWatchPoint[]> batches = new();
    private readonly DispatcherTimer traceDisplay = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? traceStop;
    private bool Tracing => traceStop != null;
    private bool HardwareBusy => Tracing && !simulation;
    private bool simulation, independent = true;
    private int period = 50, span = 10, speed = 500000;
    private int verifyPercent;
    private int samples;
    private double firstTime, lastTime;
    private string cancelledReason = "";
    private static readonly int[] Speeds = [100000, 500000, 1000000, 2000000];
    private static readonly int[] Periods = [20, 50, 100, 200, 500, 1000];
    private static readonly int[] Spans = [1, 2, 5, 10, 30, 60];
    private int hiddenWatches;
    private double? traceStart;
    private LyLinkWatchFormat watchFormat;

    private void InvalidateDebug(string message)
    {
        if (flashReal && !FlashRunning) ResetFlashStatus();
        targetRevision++;
        dap = null;
        mcu = null;
        target = "";
        debugNote = message;
        if (HardwareBusy) StopTrace(message);
    }

    private void StopTrace(string reason)
    {
        if (traceStop == null) return;
        cancelledReason = reason;
        traceStop.Cancel();
    }

    private async void InspectDap(bool identify)
    {
        if (busy || modal || HardwareBusy || session is not { } c) return;
        if (flashReal) ResetFlashStatus();
        busy = true;
        error = "";
        debugNote = identify ? "正在核对调试器并识别目标…" : "正在检查 WinUSB 接口…";
        dap = null;
        mcu = null;
        target = "";
        Render();
        try
        {
            await polling;
            if (disposed || session != c) return;
            var result = await Task.Run(() =>
            {
                using var usb = LyLinkDapUsb.Open(c.Hid.Serial);
                var info = new DapStatus(usb.Product, usb.Firmware, usb.PacketSize);
                if (!identify) return (info, chip: (LyLinkTargetInfo?)null);
                var route = c.Client.ReadWireless();
                CheckRoute(route);
                return (info, chip: c.Client.ReadTargetInfo());
            });
            if (disposed || session != c) return;
            dap = result.info;
            debugNote = "已确认是同一台调试器，检测完成后已释放 WinUSB。";
            if (identify)
            {
                mcu = result.chip;
                target = mcu?.Model ?? "未识别到目标";
                debugNote = mcu == null ? "未检测到目标 MCU，请核对当前从机、目标供电和 SWD 接线。" :
                    $"已识别 {mcu.Model}。开始追踪时将重新核对固件。";
            }
            Log("调试", debugNote);
        }
        catch (Exception ex)
        {
            if (disposed || session != c) return;
            mcu = null;
            debugNote = ex.Message;
            Log("调试", ex.Message);
        }
        finally { busy = false; Render(); }
    }

    private static void CheckRoute(LyLinkWireless radio)
    {
        if (radio.Role == LyLinkWirelessRole.Remote || radio.State == LyLinkWirelessState.Pairing ||
            radio.State == LyLinkWirelessState.Connected && LyLinkRoute.From(radio)?.CanSend != true ||
            !Enum.IsDefined(radio.State) || !Enum.IsDefined(radio.Role))
            throw new InvalidOperationException("暂时无法确认连接对象，请在「无线管理」核对主机和从机。");
    }

    private void ResetSeries()
    {
        series.Clear();
        batches.Clear();
        Array.Clear(latest);
        hiddenWatches = 0;
        traceStart = null;
        samples = 0;
        firstTime = lastTime = 0;
        traceNote = "";
        simulation = false;
    }

    private async void ImportElf()
    {
        if (disposed || Tracing || modal || XamlRoot == null) return;
        string? file = null;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".elf");
            picker.FileTypeFilter.Add(".axf");
            file = (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
        if (file != null && !disposed) await LoadImage(file);
    }

    private async Task LoadImage(string file)
    {
        if (Tracing || busy || modal || disposed) return;
        if (samples > 0 && !await ReplaceSamples()) return;
        busy = true;
        error = "";
        hint = "正在解析 ELF 符号表和调试信息…";
        Render();
        try
        {
            var parsed = await Task.Run(() => LyLinkElf.Load(file));
            if (disposed) return;
            if (parsed.Symbols.Length == 0)
                throw new InvalidDataException("未找到可追踪的 SRAM 标量。请使用保留符号表的 ARM 构建文件。");
            imageName = System.IO.Path.GetFileName(file);
            manualTarget = null;
            imageFile = parsed;
            watches.Clear();
            ResetSeries();
            traceNote = $"已解析 {parsed.Symbols.Length:N0} 个标量，点击「选择变量」浏览符号。";
            Log("ELF", imageName + " · " + traceNote);
        }
        catch (Exception ex) { if (!disposed) Warn("导入失败 · " + ex.Message); }
        finally { busy = false; hint = ""; Render(); }
    }

    private Task<bool> ReplaceSamples() => Dialog("替换当前采样",
        Wrap("当前曲线和采样记录将被替换。如需保存，请先导出 CSV。"), "继续");

    private async void BeginTrace(bool demo)
    {
        if (busy || modal || Tracing || disposed) return;
        var c = session;
        var elf = imageFile;
        var route = LyLinkRoute.From(radio);
        var expectedChip = mcu;
        int revision = targetRevision;
        if (!demo && (c == null || watches.Count == 0)) return;
        if (!demo && elf == null && !ManualReady)
        { Warn("请先识别当前开发板，重新核对手动地址。"); return; }
        if (samples > 0 && !await ReplaceSamples()) return;
        if (!demo)
        {
            var body = Sized(V(10, T("LY-Link  ·  " + c!.Hid.Serial, 14, true), Wrap(RouteName), Wrap(elf == null ? $"手动地址 · {expectedChip!.Model}" : imageName, 14, Ink),
                Wrap(elf == null ? "本次不校验固件，仅按已核对的内存范围只读采样。请确认所选地址属于当前程序。" : $"将独占调试口，通过 SWD 比对固件并读取 {watches.Count} 个变量。请先退出其他调试器，确认目标板和文件匹配。"),
                Wrap("读取会占用总线，可能暂停 RTT。不会停核、复位或写入目标内存。", 13, Gold)), 405);
            if (!await Dialog("开始只读追踪", body, "核对并开始") || c != session || elf != imageFile) return;
            if (revision != targetRevision || route != LyLinkRoute.From(radio))
            {
                Warn("确认期间目标状态已变化，请核对后重新开始。");
                return;
            }
            nextRadio = 0;
        }
        if (disposed || Tracing || busy) return;
        if (demo && elf == null && watches.Count == 0)
        {
            manualTarget = null;
            manualSerial = null;
            watches.Add(new(new("motor_rpm", 0x20000008, 4, false, ".bss"), ValueTypeCode.UInt32));
            watches.Add(new(new("temperature_c", 0x20000010, 4, false, ".bss"), ValueTypeCode.Float32));
            watches.Add(new(new("current_ma", 0x20000000, 2, true, ".data"), ValueTypeCode.UInt16));
        }
        if (watches.Count == 0) { Warn("请先添加变量。"); return; }
        ResetSeries();
        var selection = watches.ToArray();
        var dispatcher = DispatcherQueue;
        var stop = traceStop = new();
        simulation = demo;
        cancelledReason = "";
        error = "";
        traceNote = demo ? "模拟数据 · 未读取目标内存" : "正在核对调试器与目标…";
        verifyPercent = -1;
        traceDisplay.Tick += DisplayTrace;
        traceDisplay.Start();
        Log("追踪", demo ? "启动模拟追踪" : "请求只读 SWD 追踪");
        Render();
        try
        {
            await Task.Run(() => Collect(c, route, expectedChip, elf, selection, demo, dispatcher, stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (string.IsNullOrEmpty(cancelledReason)) cancelledReason = "追踪中止 · " + ex.Message;
        }
        finally
        {
            traceDisplay.Stop();
            traceDisplay.Tick -= DisplayTrace;
            traceStop = null;
            stop.Dispose();
            if (!disposed)
            {
                Drain();
                traceNote = cancelledReason.Length > 0 ? cancelledReason : "已停止";
                if (!demo) traceNote += " · 调试接口已释放";
                Log("追踪", traceNote);
                Render();
            }
        }
    }

    private void Collect(Connection? c, LyLinkRoute? expected, LyLinkTargetInfo? expectedChip,
        LyLinkElf? elf, LyLinkWatchVariable[] selection, bool demo,
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher, CancellationToken token)
    {
        if (demo) { Sample(null, selection, token); return; }
        token.ThrowIfCancellationRequested();
        using var usb = LyLinkDapUsb.Open(c!.Hid.Serial, 1750);
        var route = c.Client.ReadWireless();
        CheckRoute(route);
        if (expected is not { CanSend: true } || expected != LyLinkRoute.From(route) ||
            route.State == LyLinkWirelessState.Connected && !route.PeerTarget)
            throw new InvalidOperationException("尚未确认当前开发板。请先在调试接口页检测目标，并核对无线链路。");
        token.ThrowIfCancellationRequested();
        var info = c.Client.ReadTargetInfo() ?? throw new InvalidOperationException("未识别到目标芯片，请核对 SWD 接线和供电。");
        if (expectedChip != null && expectedChip != info)
            throw new InvalidOperationException("目标信息已变化，请先在调试接口页重新识别。");
        token.ThrowIfCancellationRequested();
        var identity = new DapStatus(usb.Product, usb.Firmware, usb.PacketSize);
        dispatcher.TryEnqueue(() =>
        {
            if (disposed || session != c || token.IsCancellationRequested) return;
            if (flashReal) ResetFlashStatus();
            dap = identity;
            mcu = info;
            target = info.Model;
            debugNote = "已核对调试器序列号和目标信息。";
            if (page == 5) Render();
        });
        using var reader = elf != null ? new LyLinkWatchReader(info, elf, selection, usb.Exchange, usb.PacketSize)
            : expectedChip == info ? LyLinkWatchReader.ReadKnownRam(info, selection, usb.Exchange, usb.PacketSize)
            : throw new InvalidOperationException("开发板已改变，请重新核对地址。");
        reader.Verify(speed, token, p => Volatile.Write(ref verifyPercent, p));
        var verified = c.Client.ReadWireless();
        if (LyLinkRoute.From(verified) != expected || verified.State == LyLinkWirelessState.Connected && !verified.PeerTarget)
            throw new InvalidOperationException("固件核对期间无线连接已变化。");
        Sample(reader, selection, token);
    }

    private void Sample(LyLinkWatchReader? reader, LyLinkWatchVariable[] selection, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        long due = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var points = reader == null ? Simulate(selection, clock.Elapsed.TotalSeconds) : reader.Poll(clock, period, token);
            if (batches.Count >= 128) throw new IOException("界面更新积压，已停止采样以防止数据丢失。");
            batches.Enqueue(points);
            // Anchor the period to a monotonic clock. Skip missed deadlines instead of replaying them.
            long now = clock.ElapsedMilliseconds;
            due = Math.Max(due + period, now);
            int wait = (int)(due - now);
            if (wait > 0) token.WaitHandle.WaitOne(wait);
        }
    }

    private static LyLinkWatchPoint[] Simulate(LyLinkWatchVariable[] variables, double t)
    {
        return variables.Select((v, i) =>
        {
            double pulse = Math.Max(0, Math.Sin(2.1 * t));
            double wave = (i % 3) switch
            {
                0 => 1400 + 220 * Math.Sin(3.3 * t) + 38 * Math.Sin(14 * t),
                1 => 31.5 + 2.3 * Math.Sin(1.1 * t + 1.3) + 0.15 * Math.Sin(17 * t),
                _ => 95 + 72 * pulse * pulse + 8 * Math.Sin(18 * t + .4)
            };
            byte[] data = v.Type switch
            {
                ValueTypeCode.Float32 => BitConverter.GetBytes((float)wave),
                ValueTypeCode.Float64 => BitConverter.GetBytes(wave),
                ValueTypeCode.Bool => [(byte)(pulse > .4 ? 1 : 0)],
                ValueTypeCode.Int8 or ValueTypeCode.UInt8 => [(byte)(wave % 120)],
                _ => BitConverter.GetBytes((long)Math.Round(wave))[..v.Symbol.Size]
            };
            return v.Decode(i, data, t, false);
        }).ToArray();
    }

    private void Drain()
    {
        while (batches.TryDequeue(out var points))
        {
            series.Append(points);
            if (samples == 0) firstTime = points[0].Seconds;
            lastTime = points[0].Seconds;
            samples++;
        }
        ReadTraceEnd();
    }

    private void ReadTraceEnd()
    {
        var view = series.Points;
        double start = LyLinkSeries.WindowStart(view, span, traceStart);
        int end = LyLinkSeries.WindowEnd(view, span, start);
        Array.Clear(latest);
        for (int i = end - 1; i >= 0 && i >= end - 2 * watches.Count && view[i].Seconds >= start; i--)
            latest[view[i].Channel] ??= view[i];
    }

    private void DisplayTrace(object? sender, object args)
    {
        if (disposed) return;
        Drain();
        if (!simulation)
        {
            int percent = Volatile.Read(ref verifyPercent);
            traceNote = percent switch { < 0 => "正在核对调试器与目标…", < 100 => $"核对 ELF 加载段  {percent}%", _ => "固件已匹配 · 只读采样" };
        }
        if (page == 6 && visible) foreach (var update in refresh) update();
    }

    private async void ExportTrace()
    {
        if (disposed || modal || XamlRoot == null) return;
        var snapshot = series.Window(span, traceStart);
        if (snapshot.Length == 0) return;
        bool demo = simulation;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"LY-Link-{(demo ? "SIM" : "SWD")}-{DateTime.Now:yyyyMMdd-HHmmss}",
                DefaultFileExtension = ".csv"
            };
            picker.FileTypeChoices.Add("CSV 表格", new[] { ".csv" });
            if (await picker.PickSaveFileAsync() is not { Path: string file } || disposed) return;
            if (!file.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 CSV 文件。");
            var csv = await Task.Run(() => LyLinkSeries.Export(snapshot, demo ? "SIM" : "SWD"));
            await File.WriteAllTextAsync(file, csv, new UTF8Encoding(true));
            Log("导出", $"变量追踪 · {snapshot.Length:N0} 个值 · {System.IO.Path.GetFileName(file)}");
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
    }
}
