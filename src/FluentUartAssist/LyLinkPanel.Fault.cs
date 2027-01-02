using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    bool faultReal, faultDivide;
    string faultElfName = "", faultWhen = "", faultProgress = "";
    LyLinkFaultImage? faultImage;
    LyLinkFaultSnapshot? faultSnapshot;
    CancellationTokenSource? faultStop;
    bool FaultBusy => faultStop != null;
    bool FaultConflict => Tracing || FlashRunning || listening || LogicRunning || McuFlashRunning || OfflineDeviceBusy;

    void ClearFault()
    {
        faultSnapshot = null;
        faultArchive = false;
        faultRecord = null;
        faultWhen = "";
        error = "";
    }

    void FaultSource(int choice)
    {
        if (disposed || busy || modal) return;
        if (faultArchive || faultReal != (choice != 0))
        {
            ClearFault();
            faultImage = null;
            faultElfName = "";
            faultReal = choice != 0;
        }
        Render();
    }

    async void ChooseFaultElf()
    {
        if (disposed || busy || modal || XamlRoot == null || FaultExample) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".elf");
            picker.FileTypeFilter.Add(".axf");
            if (await picker.PickSingleFileAsync() is not { Path: string file } || disposed) return;
            var image = await Task.Run(() => LyLinkFaultImage.Load(file));
            if (disposed) return;
            if (faultRecord is { CodeId.Length: > 0 } record && !record.MatchesCode(image))
                throw new InvalidDataException("所选 ELF 的代码与现场文件记录不符。");
            error = "";
            faultImage = image;
            faultElfName = System.IO.Path.GetFileName(file);
            Render();
        }
        catch (Exception ex) { if (!disposed) Warn("导入失败，已保留原选择。" + ex.Message); }
        finally { modal = false; }
    }

    string FaultIssue()
    {
        if (session == null || mcu == null) return "请先连接本地 LY-Link，在「调试接口」识别 MCU。";
        if (FaultConflict) return "请先结束追踪、烧录、逻辑采集、Flash 读取和数据监听。";
        if (Meter?.Tripped == true) return "已触发过流保护，请检查目标供电。";
        if (LyLinkRoute.From(radio) is not { CanSend: true, Mac: null }) return "仅支持本地 USB，请先核对连接状态。";
        try { return $"将核对 {LyLinkFaultCapture.Chip(mcu)} 的系列、容量和内核。"; }
        catch (NotSupportedException ex) { return ex.Message; }
    }

    async void CaptureFault()
    {
        if (disposed || modal || busy || !faultReal) return;
        var c = session;
        var chip = mcu;
        var route = LyLinkRoute.From(radio);
        if (c == null || chip == null || FaultConflict ||
            Meter?.Tripped == true || route is not { CanSend: true, Mac: null })
        { Warn(FaultIssue()); return; }
        LyLinkFlashChip model;
        try { model = LyLinkFaultCapture.Chip(chip); }
        catch (NotSupportedException ex) { Warn(ex.Message); return; }
        var image = faultImage;
        int revision = targetRevision, frequency = speed;
        bool? power = Meter?.Powered;
        if (!await Dialog("确认暂停内核并采集异常现场", Sized(V(11,
            T($"{model}   ·   SWD {frequency / 1000} kHz", 16, true), Mono(c.Hid.Serial),
            Wrap(image == null ? "未选择 ELF，仅采集寄存器和异常帧。" : $"先逐段核对固件与 {faultElfName}，不一致将取消采集。"),
            Wrap("若内核正在运行，将短暂停核，读取寄存器和异常栈后尝试恢复。若内核原本已暂停，将保持暂停。", 14, Ink),
            Wrap("停核会中断实时控制，外设和看门狗可能继续运行。请确认目标可暂停并关闭其他调试器。断线时无法保证恢复。", 13, Red)),
            396), "确认停核并读取")) return;
        if (disposed || busy || page != 23 || c != session || mcu != chip || targetRevision != revision ||
            FaultConflict || !faultReal || Meter?.Tripped == true || image != faultImage) return;
        if (!MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用调试接口。"); return; }
        using var stop = new CancellationTokenSource();
        faultStop = stop;
        busy = true;
        ClearFault();
        faultProgress = image == null ? "正在核对目标并采集…" : "正在比对固件并采集…";
        try
        {
            Render();
            await polling;
            if (disposed) return;
            if (FaultConflict) throw new InvalidOperationException("采集前设备占用状态已变化，请检查其他任务。");
            void Guard()
            {
                if (disposed || session != c || targetRevision != revision ||
                    LyLinkRoute.From(c.Client.ReadWireless()) != route)
                    throw new IOException("原连接或调试链路发生变化。");
                if (c.HasMeter)
                {
                    var meter = c.Client.ReadMeter();
                    if (meter.Tripped || meter.Powered != power) throw new IOException("目标供电状态已变化。");
                }
            }
            var result = await Task.Run(() =>
            {
                stop.Token.ThrowIfCancellationRequested();
                Guard();
                using var usb = LyLinkDapUsb.Open(c.Hid.Serial, 1800);
                if (c.Client.ReadTargetInfo() != chip) throw new IOException("目标 MCU 已改变，请重新识别。");
                return LyLinkFaultCapture.Inspect(usb, chip, frequency, Guard, image, stop.Token);
            });
            if (disposed) return;
            faultWhen = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  ·  {model}  ·  {c.Hid.Serial}";
            uint maxRam = model == LyLinkFlashChip.STM32F103RC ? 48u * 1024 : 128u * 1024;
            faultRecord = LyLinkFaultRecord.Create(faultWhen, chip with { RamSize = Math.Min(chip.RamSize, maxRam) }, false, result, image);
            faultSnapshot = result;
            Log("HardFault", result.Exception + (result.WasHalted ? " · 保持原停核状态" : " · 已恢复运行"));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (!disposed) { error = "已取消采集，未生成快照。"; Log("HardFault", error); }
        }
        catch (Exception ex)
        {
            if (disposed) return;
            error = "异常采集失败。" + ex.Message;
            Log("HardFault", error);
            InvalidateDebug("调试状态已变化，请重新识别目标。");
        }
        finally
        {
            MainWindow.FlashLease.Release();
            busy = false;
            faultStop = null;
            nextMeter = nextRadio = 0;
            if (!disposed) Render();
        }
    }

    string FaultLocation(uint address)
    {
        if (FaultExample)
            return address switch
            {
                0x080001a4 => "HardFault_Handler  ·  stm32_it.c:48",
                0x08000419 => "main  ·  main.c:71",
                0x08000516 => "readSensor  ·  sensor.c:32",
                0x08000624 => "scaleValue  ·  math.c:19",
                _ => ""
            };
        return faultImage?.Resolve(address) ?? "";
    }

    static IEnumerable<(string Name, uint Value)> FaultRegisters(LyLinkFaultSnapshot snap)
    {
        yield return ("CFSR", snap.Cfsr);
        yield return ("HFSR", snap.Hfsr);
        yield return ("SHCSR", snap.Shcsr);
        yield return ("DFSR", snap.Dfsr);
        yield return ((snap.Cfsr & 0x80) != 0 ? "MMFAR" : "MMFAR *", snap.Mmfar);
        yield return ((snap.Cfsr & 0x8000) != 0 ? "BFAR" : "BFAR *", snap.Bfar);
        for (int i = 0; i < snap.Registers.Length; i++)
        {
            string label = i switch { 13 => "SP", 14 => "LR", 15 => "PC", 16 => "xPSR", 17 => "MSP", 18 => "PSP", _ => "R" + i };
            yield return (label, snap.Registers[i]);
        }
    }

    static readonly string[] FaultStackNames = ["R0", "R1", "R2", "R3", "R12", "LR", "PC", "xPSR"];

    async void SaveFault(LyLinkFaultSnapshot snap)
    {
        if (disposed || busy || modal || XamlRoot == null) return;
        modal = true;
        try
        {
            var save = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"HardFault-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".txt" };
            save.FileTypeChoices.Add("文本报告", new[] { ".txt" });
            if (await save.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 TXT 文件。");
            var report = new StringBuilder().AppendLine(FaultExample ? "离线示例 · 模拟数据" : faultWhen).AppendLine(snap.Exception);
            if (!FaultExample) report.AppendLine(snap.WasHalted ? "采集时保留原暂停状态" : "采集后已恢复运行");
            if (faultImage != null) report.AppendLine(FaultSymbolStatus + "  " + faultElfName);
            foreach (string cause in snap.Causes()) report.AppendLine(cause);
            report.AppendLine().AppendLine("寄存器  ·  * 表示地址无效");
            foreach (var (name, value) in FaultRegisters(snap))
                report.AppendLine($"{name,-8}  0x{value:X8}  {(name is "PC" or "LR" ? FaultLocation(value) : "")}");
            report.AppendLine().AppendLine(snap.FrameNote);
            if (snap.Frame is { } frame)
            {
                report.AppendLine($"{frame.Stack} 0x{frame.Address:X8}  推断原 SP 0x{frame.OriginalSp:X8}");
                for (int i = 0; i < 8; i++)
                    report.AppendLine($"{FaultStackNames[i],-8}  0x{frame.Words[i]:X8}  {(i is 5 or 6 ? FaultLocation(frame.Words[i]) : "")}");
            }
            await File.WriteAllTextAsync(path, report.ToString(), new UTF8Encoding(true));
            if (!disposed) { Log("HardFault", "已导出异常报告"); Render(); }
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
    }

    FrameworkElement FaultPage()
    {
        var snap = faultReal || faultArchive ? faultSnapshot : LyLinkFaultSnapshot.Example(faultDivide);
        var heading = H(9, T("HardFault 分析", 18, true),
            Segments(["离线示例", "实机"], faultArchive ? -1 : faultReal ? 1 : 0, FaultSource));
        var actions = H(7);
        if (snap != null) actions.Children.Add(Allow(Btn("导出报告", () => SaveFault(snap), "\uE74E"), !busy));
        if (faultReal)
        {
            if (FaultBusy)
                actions.Children.Add(Btn("取消采集", () => faultStop?.Cancel(), kind: "red"));
            else actions.Children.Add(Allow(Btn("采集现场", CaptureFault, "\uE722", "blue"), !busy));
        }
        else if (!faultArchive) actions.Children.Add(Segments(["总线错误", "整数除零"], faultDivide ? 1 : 0,
            i => { faultDivide = i == 1; Render(); }));
        var header = V(10);
        header.Children.Add(narrow ? V(9, heading, actions) : Between(heading, actions));
        var files = H(7, Allow(Btn("打开现场", OpenFaultRecord, "\uE8E5"), !busy));
        if (snap != null) files.Children.Add(Allow(Btn("保存现场", () => StoreFaultRecord(snap), "\uE74E"), !busy));
        header.Children.Add(Between(Wrap(faultArchive ? "正在查看本地文件 · 不访问开发板" : "保存 JSON 后可随时重开，记录可能包含设备序列号。", 12), files));
        if (!FaultExample)
        {
            if (!faultArchive) header.Children.Add(Wrap(FaultBusy ? faultProgress : FaultIssue(), 13, FaultBusy ? Blue : Muted));
            var elf = H(6, Allow(Btn(faultImage == null ? "选择 ELF" : "更换 ELF", ChooseFaultElf), !busy));
            if (faultImage != null)
                elf.Children.Add(Allow(Link("移除", () => { faultImage = null; faultElfName = ""; error = ""; Render(); }), !busy));
            header.Children.Add(Between(Wrap(faultImage == null ? (faultArchive ? "补选 ELF / AXF 可重新定位源码。" : "可选 ELF / AXF，用于核对固件并定位源码。") :
                $"{faultElfName}  ·  {faultImage.FunctionCount:N0} 个函数  ·  {faultImage.LineCount:N0} 个行号区间", 13), elf));
            if (snap != null)
                header.Children.Add(Wrap("记录  ·  " + faultWhen + (snap.WasHalted ? "  ·  采集时已暂停" : "  ·  采集后已恢复")
                    + (faultImage != null ? "  ·  " + FaultSymbolStatus : ""), 13,
                    faultImage != null && faultRecord?.MatchesCode(faultImage) != true ? Gold : Green));
        }
        else header.Children.Add(Wrap("示例含模拟的处理程序、异常帧与源码位置，未访问目标。", 13));
        if (snap == null)
            return V(12, Panel(header), Panel(V(10, T("采集说明", 16, true),
                Wrap("连接并识别本地目标，按需选择同一构建的 ELF。比对不一致时，将在停核前停止。"),
                Wrap("采集需暂停内核。调试期间外设和看门狗可能继续运行，请先确认设备可安全暂停。", 14, Gold))));
        var summary = V(5, T(snap.Frame != null ? $"栈中指令地址（推断）  0x{snap.Frame.Pc:X8}" : $"当前指令地址  0x{snap.Pc:X8}", 16, true, Blue));
        if ((snap.Cfsr & 0x8000) != 0) summary.Children.Add(Mono($"总线异常地址    0x{snap.Bfar:X8}", 14, Gold));
        if ((snap.Cfsr & 0x80) != 0) summary.Children.Add(Mono($"内存异常地址    0x{snap.Mmfar:X8}", 14, Gold));
        if (snap.Frame == null) summary.Children.Add(Wrap("没有可靠的异常栈，当前指令地址可能位于错误处理程序。", 13, Gold));
        header.Children.Add(Box(summary, Soft, 10));
        var info = V(11, Between(T("异常原因", 16, true), Badge(snap.Exception, Gold, Bg)));
        string[] reasons = snap.Causes().ToArray();
        if (reasons.Length == 0) info.Children.Add(Wrap("没有可识别的 CFSR / HFSR 故障标志。"));
        foreach (var reason in reasons) info.Children.Add(Wrap(reason, 14, Ink));
        info.Children.Add(Rule());
        info.Children.Add(FaultAddress("当前 PC", snap.Pc));
        info.Children.Add(FaultAddress("当前 LR", snap.Lr));
        var stack = V(10, T("异常堆栈", 16, true));
        if (snap.Frame is { } frame)
        {
            stack.Children.Add(Wrap($"{frame.Stack}  0x{frame.Address:X8}  ·  {(frame.Extended ? "浮点扩展帧" : "基本帧")}  ·  推断原 SP  0x{frame.OriginalSp:X8}", 13));
            stack.Children.Add(Box(V(12, FaultAddress("异常帧 PC", frame.Pc), FaultAddress("返回 LR", frame.Lr)), Soft, 12));
            stack.Children.Add(FaultGrid(frame.Words.Select((v, i) => (FaultStackNames[i], v)).ToArray(), 2));
        }
        stack.Children.Add(Wrap(snap.FrameNote, 13, snap.Frame == null ? Gold : Muted));
        var left = Panel(info);
        var right = Panel(stack);
        FrameworkElement detail = narrow ? V(12, left, right) : Cols((1, Anchor(left, r: 6)), (1.1, Anchor(right, l: 6)));
        return V(12, Panel(header), detail, Panel(V(12, Between(T("故障与内核寄存器", 16, true), Small("* 地址无效")),
            FaultGrid(FaultRegisters(snap).ToArray(), tight ? 2 : narrow ? 3 : 4))));
    }

    FrameworkElement FaultAddress(string name, uint value)
    {
        var label = V(4, Between(T(name, 14, true), Mono($"0x{value:X8}", 16, Blue)));
        if (FaultLocation(value) is { Length: > 0 } location) label.Children.Add(Wrap(location, 13, Ink));
        return label;
    }

    FrameworkElement FaultGrid((string Name, uint Value)[] values, int columns)
    {
        var grid = V(7);
        foreach (var chunk in values.Chunk(columns))
        {
            var parts = new List<(double, FrameworkElement)>();
            foreach (var (name, value) in chunk)
            {
                var number = Mono($"0x{value:X8}", 13, name.EndsWith('*') ? Muted : Ink);
                number.IsTextSelectionEnabled = true;
                parts.Add((1, Anchor(Box(Between(Mono(name, 13, Muted), number), Bg, 7, 5), r: 6)));
            }
            while (parts.Count < columns) parts.Add((1, new Border()));
            grid.Children.Add(Cols(parts.ToArray()));
        }
        return grid;
    }
}
