using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Globalization;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkMemory? memorySnapshot, memoryBaseline;
    private uint[] memoryDiff = [];
    private readonly SortedSet<uint> memoryBookmarks = [];
    private void ClearMemoryBaseline()
    {
        memoryBaseline = null;
        memoryDiff = [];
    }
    private readonly LyLinkMemoryDemo memoryDemo = new();
    private CancellationTokenSource? memoryStop;
    private bool memoryReal, memoryWriting;
    private int memoryRevision, memoryDone, memoryHit, memorySearchType, memoryEditType;
    private uint memoryCursor;
    private byte[] memoryPattern = [];
    private uint[] memoryMatches = [];
    private string memoryQuery = "", memoryNote = "", memorySearchLabel = "";
    private bool MemoryRunning => memoryStop != null;
    private bool MemoryHasData => memorySnapshot != null;
    private bool MemoryIdle => !busy && !modal && !disposed && !Tracing && !FlashRunning && !MemoryRunning && page == 22;
    private void CancelMemory() => memoryStop?.Cancel();
    private static readonly string[] MemoryTypes = ["HEX", "UInt8", "Int8", "UInt16", "Int16", "UInt32", "Int32", "Float32", "UTF-8"];

    private string MemoryBlocker()
    {
        if (Tracing || FlashRunning) return "请先停止变量追踪或烧录。";
        if (!memoryReal) return "";
        if (session == null || mcu == null) return "请连接 LY-Link 并在「调试接口」识别 MCU。";
        if (listening) return "请先停止 UART / RTT 数据监听。";
        if (Meter?.Tripped == true) return "请先核对目标供电与过流状态。";
        if (LyLinkRoute.From(radio) is not { CanSend: true } ||
            radio is { State: LyLinkWirelessState.Connected, PeerTarget: false })
            return "目标链路尚未就绪。";
        return "";
    }

    private bool MemoryWritable(LyLinkMemory snapshot) => MemoryIdle && MemoryBlocker() == "" &&
        snapshot == memorySnapshot && (snapshot.Simulated ? !memoryReal : memoryReal && memoryRevision == targetRevision &&
            mcu == snapshot.Target && snapshot.Serial == session?.Hid.Serial);

    private void ResetMemorySearch()
    {
        memoryPattern = [];
        memoryMatches = [];
        memoryHit = 0;
        memorySearchLabel = "";
    }

    private void SelectMemoryMode(bool real)
    {
        if (!MemoryIdle || real == memoryReal) return;
        memoryReal = real;
        memorySnapshot = null;
        ClearMemoryBaseline();
        memoryBookmarks.Clear();
        memoryNote = memoryQuery = error = "";
        ResetMemorySearch();
        StateChanged?.Invoke();
        Render();
    }

    private void StartMemoryRead() => RunMemory(null);

    private async void RunMemory(LyLinkMemoryEdit? edit)
    {
        if (!MemoryIdle) return;
        if (MemoryBlocker() is { Length: > 0 } reason) { Warn(reason); return; }
        if (edit != null && (memorySnapshot == null || !MemoryWritable(memorySnapshot))) return;
        bool real = memoryReal, writing = edit != null;
        var c = session;
        var expected = mcu;
        var previous = memorySnapshot;
        var route = LyLinkRoute.From(radio);
        bool? powered = Meter?.Powered;
        int revision = targetRevision, clock = speed;
        if (real && !MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在占用调试接口。"); return; }
        using var stop = new CancellationTokenSource();
        memoryStop = stop;
        memoryWriting = writing;
        memoryDone = 0;
        busy = true;
        memoryNote = error = "";
        var token = stop.Token;
        bool started = false;
        try
        {
            Render();
            await polling;
            if (disposed) return;
            token.ThrowIfCancellationRequested();
            IProgress<int> progress = new Progress<int>(bytes =>
            {
                if (memoryStop != stop || disposed) return;
                memoryDone = bytes;
                if (page == 22) foreach (var update in refresh) update();
            });
            LyLinkMemory result;
            if (real)
            {
                if (c == null || expected == null || c != session || revision != targetRevision ||
                    route != LyLinkRoute.From(radio) || powered != Meter?.Powered || MemoryBlocker() != "" ||
                    previous != memorySnapshot || writing && revision != memoryRevision)
                    throw new InvalidOperationException("目标或快照已变化，请重新识别。");
                if (!writing && !await Dialog("确认读取主 SRAM", Sized(V(11,
                    T($"{c.Hid.Serial}   ·   {expected.Model}", 15, true),
                    Mono($"0x{expected.RamStart:X8}   ·   {expected.RamSize:N0} B"),
                    Wrap($"{RouteName}   ·   SWD {clock / 1000} kHz"),
                    Wrap("读取不暂停目标程序。快照各处的采样时刻可能不同，读取期间请关闭其他调试器。", 13, Gold)),
                    380), "读取 SRAM")) return;
                void Guard()
                {
                    token.ThrowIfCancellationRequested();
                    if (disposed || session != c || revision != targetRevision) throw new IOException("原连接已失效。");
                    var actual = c.Client.ReadWireless();
                    if (LyLinkRoute.From(actual) != route || actual.State == LyLinkWirelessState.Connected && !actual.PeerTarget)
                        throw new IOException("目标连接变化。");
                    if (c.HasMeter)
                    {
                        var current = c.Client.ReadMeter();
                        if (current.Tripped || current.Powered != powered) throw new IOException("目标供电状态已变化。");
                    }
                }
                started = true;
                result = await Task.Run(() =>
                {
                    Guard();
                    using var usb = LyLinkDapUsb.Open(c.Hid.Serial, 1800);
                    if (c.Client.ReadTargetInfo() != expected) throw new IOException("调试器报告的 MCU 已变化。");
                    return edit == null ? LyLinkMemoryAccess.Read(usb, expected, clock, Guard, token, progress.Report) :
                        LyLinkMemoryAccess.Commit(usb, expected, edit, clock, Guard, token);
                }, token);
            }
            else result = edit == null ? memoryDemo.Read() : memoryDemo.Commit(edit);
            if (disposed) return;
            if (previous != null && !previous.SameDevice(result)) memoryBookmarks.Clear();
            memoryBookmarks.RemoveWhere(address => !result.Target.ContainsRam(address, 1));
            if (memoryBaseline is { } baseline)
            {
                if (result.SameDevice(baseline) && baseline.Start < result.End && result.Start < baseline.End)
                    memoryDiff = result.Differences(baseline);
                else ClearMemoryBaseline();
            }
            memorySnapshot = result;
            memoryRevision = revision;
            ResetMemorySearch();
            if (edit != null)
            {
                memoryCursor = edit.Address;
                memoryNote = $"0x{edit.Address:X8}   {edit.Before} → {edit.After}   ·   已回读匹配。其余地址保留原快照。";
            }
            else
            {
                if (previous == null || !result.Target.ContainsRam(memoryCursor, 1) || previous.Target != result.Target)
                    memoryCursor = result.Start;
                memoryNote = $"已读取 {result.Length:N0} B。";
            }
            Log("内存", memoryNote);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { memoryNote = "已取消，保留上一次快照。"; }
        catch (Exception ex)
        {
            if (disposed) return;
            if (real && started) InvalidateDebug("内存操作中断，请重新核对目标。");
            error = (writing ? "SRAM 编辑失败 · " : "SRAM 读取失败 · ") + ex.Message;
            Log("内存", error);
        }
        finally
        {
            if (real) MainWindow.FlashLease.Release();
            busy = memoryWriting = false;
            memoryStop = null;
            nextRadio = nextMeter = 0;
            if (!disposed) { StateChanged?.Invoke(); Render(); }
        }
    }

    private async void EditMemory()
    {
        if (memorySnapshot is not { } snap || !MemoryWritable(snap)) return;
        uint address = memoryCursor;
        var input = new TextBox { Header = "新值", FontFamily = new("Consolas"), MaxLength = 32 };
        var current = Wrap("", 13, Blue);
        void UpdateKind(int i)
        {
            memoryEditType = i;
            string value = i == 0 ? $"{snap[address]:X2}" : snap.Format(address, (LyLinkMemoryType)i);
            current.Text = $"快照当前值   {value}";
            input.Text = value == "—" ? "" : value;
        }
        var type = Select("数据类型", MemoryTypes[..^1], memoryEditType, UpdateKind, 144);
        UpdateKind(memoryEditType);
        if (!await Dialog("编辑 SRAM", Sized(V(10, Between(Mono($"0x{address:X8}"), type), current,
            input, Wrap("数值使用小端序。HEX 按输入顺序修改 1、2 或 4 字节，起始地址需按长度对齐。", 13)), 370), "预览修改") ||
            !MemoryWritable(snap)) return;
        LyLinkMemoryEdit edit;
        try { edit = snap.Prepare(address, input.Text, (LyLinkMemoryType)memoryEditType); }
        catch (ArgumentException e) { Warn(e.Message); return; }
        var body = Sized(V(10, Wrap($"{snap.Serial}   ·   {snap.Target.Model}", 14, Ink),
            Mono($"0x{address:X8}   ·   {edit.Width} B   ·   {MemoryTypes[memoryEditType]}"),
            Box(V(6, Mono("原值   " + edit.Before, 15), Mono("新值   " + edit.After, 15, Blue)), Bg, 12),
            Wrap(memoryReal ? "写入立即影响运行中的程序。请确认该位置为专用测试变量，避免修改栈、指针或控制状态。写前核对芯片与原值，写后回读一次。" :
                "仅更新本会话的模拟 SRAM。", 13, memoryReal ? Red : Muted)), 388);
        if (!await Dialog("确认本次写入", body, "写入并回读")) return;
        if (!MemoryWritable(snap) || memoryCursor != address) { Warn("目标或快照已变化，未写入。"); return; }
        RunMemory(edit);
    }

    private async void JumpMemory()
    {
        if (!MemoryIdle || memorySnapshot is not { } snap) return;
        var field = new TextBox { Header = "十六进制地址", FontFamily = new("Consolas"), Text = $"0x{memoryCursor:X8}", MaxLength = 12 };
        if (!await Dialog("跳转地址", Sized(V(8, Mono($"0x{snap.Start:X8} – 0x{snap.End - 1:X8}"), field), 320), "跳转")) return;
        string s = field.Text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint address) ||
            !snap.Target.ContainsRam(address, 1)) { Warn("地址超出当前 SRAM 快照。"); return; }
        MoveMemory(address);
    }

    private void MoveMemory(uint address)
    {
        if (!MemoryIdle || memorySnapshot?.Target.ContainsRam(address, 1) != true) return;
        memoryCursor = address;
        error = "";
        Render();
    }

    private void SearchMemory()
    {
        if (!MemoryIdle || memorySnapshot is not { } snap) return;
        try
        {
            var bytes = LyLinkMemory.Encode(memoryQuery, (LyLinkMemoryType)memorySearchType);
            var matches = snap.Find(bytes);
            memoryMatches = matches;
            memoryPattern = bytes;
            memorySearchLabel = $"{MemoryTypes[memorySearchType]} · {memoryQuery}";
            memoryHit = 0;
            error = "";
            if (matches.Length > 0) memoryCursor = matches[0];
            Render();
        }
        catch (ArgumentException ex) { ResetMemorySearch(); Warn(ex.Message); }
    }

    private async void SaveMemory()
    {
        if (!MemoryIdle || memorySnapshot is not { } snap || XamlRoot == null) return;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"SRAM-{snap.Start:X8}-{snap.Time:yyyyMMdd-HHmmss}", DefaultFileExtension = ".bin" };
            picker.FileTypeChoices.Add("SRAM 快照", new[] { ".bin" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 BIN 文件。");
            string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await File.WriteAllBytesAsync(part, snap.Read(snap.Start, snap.Length));
                File.Move(part, path, true);
            }
            finally { File.Delete(part); }
            memoryNote = "已保存快照 · " + System.IO.Path.GetFileName(path);
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); }
        finally { modal = false; Render(); }
    }
}
