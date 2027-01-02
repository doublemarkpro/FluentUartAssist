using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;
using Windows.ApplicationModel.DataTransfer;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private sealed class BusState(int index, string name)
    {
        public int Page => index;
        public string Name => name;
        public bool Real;
        public readonly List<LyLinkBusStep> Steps = [];
        public string StepName = "", Expected = "", Delay = "500";
        public LyLinkBusEntry? Baseline;
        public int ByteIndex;
        public bool Expanded;
        public bool ReadBack;
        public string Note = "";
        public readonly List<LyLinkBusEntry> History = [];
        public long Total;
        public int Offset;
        public LyLinkBusEntry? Current => History.FirstOrDefault();
        public void Add(LyLinkBusEntry entry)
        {
            if (History.Count >= 500) History.RemoveAt(History.Count - 1);
            History.Insert(0, entry);
            Total++;
            Offset = 0;
        }
    }

    private readonly LyLinkBusSimulation busDemo = new();
    private readonly BusState i2cState = new(13, "I²C"), spiState = new(14, "SPI");
    private CancellationTokenSource? busStop;
    private int busPage = 13, busTransfers;
    private bool BusRunning => busStop != null;
    private bool BusHasData => i2cState.Total > 0 || spiState.Total > 0 || spiFavorites.Count != 0 || i2cState.Steps.Count + spiState.Steps.Count != 0;
    private bool BusIdle => !disposed && !modal && !busy && !BusRunning && !FlashRunning && !Tracing;
    private void CancelBus() => busStop?.Cancel();

    private string BusBlocker(BusState b)
    {
        if (!b.Real) return "";
        if (b == spiState && PortBusy) return "请先断开占用调试器的串口会话。";
        if (session == null) return "请先在顶部连接 LY-Link。";
        if (listening) return "请先停止 UART / RTT 数据监听。";
        if (Meter?.Tripped == true) return "请先检查目标板的供电与过流保护状态。";
        if (FlashRunning || Tracing) return "请先结束烧录或变量追踪。";
        return "";
    }

    private static int BusInteger(string text, int min, int max, string title) =>
        int.TryParse(text, out int value) && value >= min && value <= max ? value :
            throw new ArgumentException($"{title}应为 {min}–{max} 之间的整数。");

    private static string BusPins(bool spi) => spi ? "CLK → SCLK   ·   DIO → MOSI   ·   RX ← MISO   ·   TX → CS" :
        "CLK → SCL   ·   DIO ↔ SDA";

    private async void RunBus(BusState state, Func<LyLinkBusRequest> build, bool repeat = false, LyLinkBusPlan? plan = null)
    {
        if (!BusIdle || state.Page != page) return;
        if (BusBlocker(state) is { Length: > 0 } blocker) { Warn(blocker); return; }
        LyLinkBusRequest command;
        int interval;
        LyLinkBusRequest? verify = null;
        try
        {
            command = build();
            interval = plan?.DelayMs ?? (repeat ? BusInteger(i2cDelay, 50, 60000, "读取间隔 / ms") : 0);
            if (command.Kind == LyLinkBusKind.Write && state.ReadBack)
            {
                if (i2cWidth == 0) throw new ArgumentException("写后核对需要明确的寄存器地址。");
                verify = LyLinkBusRequest.I2c(i2cAddress, I2cClock, i2cRegister, Math.Min(2, i2cWidth),
                    i2cWidth == 3, command.Tx.Length - Math.Min(2, i2cWidth));
            }
        }
        catch (ArgumentException ex) { Warn(ex.Message); return; }
        bool real = state.Real;
        var connection = session;
        var route = LyLinkRoute.From(radio);
        bool? powered = Meter?.Powered;
        int revision = targetRevision;
        string source = real ? connection!.Hid.Serial : "模拟";
        if (real)
        {
            bool spi = state == spiState;
            var body = Sized(V(9, T($"LY-Link  ·  {source}", 15, true), Wrap(BusPins(spi), 13),
                Wrap(plan == null ? command.Label : $"合计 {plan.Steps.Length} 条 · {(repeat ? "循环执行" : "只执行一组")}", 14, Blue)), 380);
            if (plan != null)
            {
                var list = V(6);
                foreach (var step in plan.Steps)
                {
                    var op = step.Build(spi);
                    list.Children.Add(Wrap($"{step.Name}   ·   {op.Label}\nTX   {op.TxHex}", 13, Ink));
                }
                body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 156 });
            }
            else if (command.TxHex.Length > 0)
                body.Children.Add(new ScrollViewer { Content = Wrap("TX   " + command.TxHex, 13, Ink), MaxHeight = 125 });
            if (repeat) body.Children.Add(Wrap($"每轮完成后等待 {interval} ms，持续执行直到停止或出错。", 13, Gold));
            if (verify != null) body.Children.Add(Wrap($"写完后将再次读取同一寄存器的 {verify.Receive} 字节并核对。请确认可立即读取，且读取不会清除数据。", 13, Gold));
            string risk = command.Kind switch
            {
                LyLinkBusKind.Scan => "将依次探测非保留地址。部分器件可能对探测操作有响应。",
                LyLinkBusKind.Read => "读取可能移动设备指针或清除状态位。请核对地址、寄存器与读取长度。",
                LyLinkBusKind.Write => "将向外设写入以上字节，可能改变配置或存储内容。请核对地址和数据。",
                _ => "SPI 将发出以上完整指令，可能改变外设状态。" +
                    (plan != null ? "请逐条确认指令内容和片选方式。" : command.NoCs ? "TX 不提供片选，请确认外部片选已就绪。" : "本次传输使用一次自动片选。")
            };
            body.Children.Add(Wrap(risk, 14, Gold));
            body.Children.Add(Wrap(spi ? "请核对接线与共地，停止外部调试和串口通信。" : "请核对共地和上拉，停止外部 SWD 调试。", 13));
            if (!await Dialog("确认 " + state.Name + " 操作", body, repeat ? "开始循环" : "执行一次") ||
                !BusIdle || page != state.Page || !state.Real) return;
            if (!MainWindow.FlashLease.Wait(0)) { Warn("其他工具正在占用调试器引脚，请先结束该任务。"); return; }
        }

        using var stop = new CancellationTokenSource();
        busStop = stop;
        busTransfers = 0;
        busPage = state.Page;
        bool issued = false;
        busy = true;
        state.Note = error = "";
        try
        {
            await polling;
            if (disposed || stop.IsCancellationRequested) return;
            if (real)
            {
                if (session != connection || revision != targetRevision ||
                    route != LyLinkRoute.From(radio) || BusBlocker(state) != "")
                    throw new InvalidOperationException("调试器或目标状态已变化，未发送命令。");
                InvalidateDebug(state.Name + " 已使用调试引脚，请重新检测。");
            }
            if (command.Kind == LyLinkBusKind.Scan) i2cScanResult = null;
            Render();
            var client = real ? connection!.Client : busDemo.Client;
            void Before()
            {
                if (real)
                {
                    if (session != connection || disposed) throw new IOException("调试器连接已结束。");
                    if (route != null && LyLinkRoute.From(client.ReadWireless()) != route)
                        throw new InvalidOperationException("调试器连接变化，已停止操作。");
                    if (connection!.HasMeter)
                    {
                        var current = client.ReadMeter();
                        if (current.Tripped || powered != current.Powered)
                            throw new InvalidOperationException("供电状态发生变化，已停止操作。");
                    }
                }
                issued = true;
            }
            void Accept(LyLinkBusEntry entry)
            {
                if (disposed) return;
                state.Add(entry);
                if (entry.Error.Length == 0)
                {
                    busTransfers++;
                    if (command.Kind == LyLinkBusKind.Scan)
                    {
                        i2cScanResult = entry;
                        i2cScanConnection = real ? connection : null;
                    }
                }
                if (page == state.Page && !disposed) foreach (var update in refresh) update();
            }
            if (plan != null) await plan.RunAsync(client, source, repeat, Accept, stop.Token, Before);
            else await command.RunAsync(client, source, interval, Accept, stop.Token, Before);
            if (verify != null)
            {
                if (stop.IsCancellationRequested) { state.Note = "操作已停止，未核对写入结果。"; return; }
                var expected = command.Tx[verify.Tx.Length..];
                await verify.RunAsync(client, source, 0,
                    entry => LyLinkBusStep.AcceptChecked(entry, expected, "写后核对", Accept), stop.Token, Before);
                state.Note = stop.IsCancellationRequested ? "已停止，请核实写入结果。" : $"已回读核对 {verify.Receive} 字节，全部一致。";
                return;
            }
            if (!disposed) state.Note = repeat ? $"已停止 · 完成 {busTransfers:N0} 次" : plan != null ? $"已执行 {busTransfers} 条，核对 {plan.Steps.Count(s => !string.IsNullOrWhiteSpace(s.Expected))} 条预期回复。" : state.Current?.Status ?? "";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            state.Note = $"已停止 · 完成 {busTransfers:N0} 次";
        }
        catch (Exception ex)
        {
            if (disposed) return;
            error = state.Name + " · " + (ex is TimeoutException ? "响应超时 · " : "") + ex.Message;
            if (real && issued && command.Kind is LyLinkBusKind.Write or LyLinkBusKind.Spi)
                error += " 请核对外设当前状态，未自动重发。";
            Log(state.Name, error);
            if (real && ex is IOException) End(error, true);
        }
        finally
        {
            if (real)
            {
                MainWindow.FlashLease.Release();
                nextRadio = nextMeter = 0;
            }
            busStop = null;
            busy = false;
            if (!disposed)
            {
                if (error == "") Log(state.Name, $"{source} · {command.Label} · {state.Note}");
                StateChanged?.Invoke();
                Render();
            }
        }
    }

    private async Task<string?> BusPick(string ext, string label, string? saveAs = null)
    {
        if (!BusIdle || XamlRoot == null) return null;
        modal = true;
        try
        {
            var hwnd = XamlRoot.ContentIslandEnvironment.AppWindowId;
            if (saveAs == null)
            {
                var open = new FileOpenPicker(hwnd);
                open.FileTypeFilter.Add(ext);
                return (await open.PickSingleFileAsync())?.Path;
            }
            var save = new FileSavePicker(hwnd) { SuggestedFileName = saveAs, DefaultFileExtension = ext };
            save.FileTypeChoices.Add(label, new[] { ext });
            if (await save.PickSaveFileAsync() is not { Path: string path }) return null;
            if (!path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 " + ext + " 文件。");
            return path;
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); return null; }
        finally { modal = false; }
    }

    private async Task BusSave(BusState state, string extension, string label, Func<string> text)
    {
        var path = await BusPick(extension, label, $"LY-Link-{(state == spiState ? "SPI" : "I2C")}-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (path == null || disposed) return;
        modal = true;
        try
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await File.WriteAllTextAsync(temp, await Task.Run(text), new UTF8Encoding(extension == ".csv"));
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            if (!disposed)
            {
                state.Note = "已保存" + label + " · " + System.IO.Path.GetFileName(path);
                error = "";
            }
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; Render(); }
    }

    private async void ExportBus(BusState state)
    {
        if (!BusIdle || state.History.Count == 0) return;
        var snapshot = state.History.AsEnumerable().Reverse().ToArray();
        await BusSave(state, ".csv", "操作历史", () => LyLinkBusEntry.Csv(snapshot));
    }

    private async void ClearBus(BusState state)
    {
        if (!BusIdle || !await Dialog("清空 " + state.Name + " 历史",
            Wrap("仅清空本页的本地收发记录和计数，不操作外设。"), "清空")) return;
        state.History.Clear();
        state.Baseline = null;
        state.Total = state.Offset = 0;
        state.Note = "";
        if (state == i2cState) i2cScanResult = null;
        StateChanged?.Invoke();
        Render();
    }

    private void CopyBus(BusState state, string data)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(data);
            Clipboard.SetContent(package);
            state.Note = "已复制 HEX";
            Render();
        }
        catch (Exception ex) { Warn(ex.Message); }
    }
}
