using FluentUartAssist.Core;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    string tapSearch = "", rttNote = "";
    int tapLane;
    readonly List<(string Text, int Format, int Suffix)> tapLibrary = [];
    bool TapMatches(LyLinkTapFrame? frame) => tapLane == 0 || frame != null && (tapLane == 2) == frame.Rtt;

    async void TapLibrary()
    {
        bool save = tapDraft.Length != 0;
        int id = 0, action = save ? 0 : 1;
        var operations = Select("命令操作", ["收藏当前输入", "载入到输入框", "删除收藏"], action, i => action = i, 230);
        var canned = tapLibrary.Select((x,i) => $"{i + 1} · {(x.Format == 0 ? "文本" : "HEX")}  {x.Text}").ToArray();
        var list = Select("本次会话的命令", canned, canned.Length > 0 ? 0 : -1, i => id = i, 350);
        if (!await Dialog("快捷命令", Sized(V(9, operations, list, Wrap("最多收藏 24 条，关闭窗口后清除。载入只替换输入框内容与发送格式，不会自动发送。", 13)), 370), "确定") || disposed) return;
        if (action == 0)
        {
            if (!save) { Warn("先在发送框中输入要收藏的内容。"); return; }
            var item = (tapDraft, sendFormat, ending);
            tapLibrary.Remove(item); tapLibrary.Insert(0, item);
            if (tapLibrary.Count > 24) tapLibrary.RemoveAt(24);
        }
        else if (tapLibrary.Count > id)
        {
            if (action == 2) tapLibrary.RemoveAt(id);
            else (tapDraft, sendFormat, ending) = tapLibrary[id];
        }
        else { Warn("当前还没有收藏。"); return; }
        Render();
    }

    bool TerminalTarget(out Connection? current)
    {
        current = session;
        if (current == null || disposed || busy || modal || Tracing || RequiresWait || HasCaptureReader ||
            Meter?.Tripped == true || LyLinkRoute.From(radio) is not { CanSend: true, Mac: null })
        { Warn("请用 USB 直连 LY-Link，检查开发板供电，先停止其他采集和调试操作。"); return false; }
        return true;
    }

    async void InspectRtt(bool fromElf)
    {
        if (!TerminalTarget(out var c) || c == null || XamlRoot == null) return;
        if (listening) { Warn("检查通道时需要使用调试接口，请先停止监听。"); return; }
        uint? hint = null;
        if (fromElf)
        {
            modal = true;
            try
            {
                var open = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                open.FileTypeFilter.Add(".elf"); open.FileTypeFilter.Add(".axf");
                if (await open.PickSingleFileAsync() is not { Path: string path }) return;
                hint = await Task.Run(() => LyLinkElf.Load(path).RttAddress);
                if (hint == null) { Warn("文件中未找到唯一的 _SEGGER_RTT 变量。"); return; }
            }
            catch (Exception e) { if (!disposed) Warn(e.Message); return; }
            finally { modal = false; }
        }
        int revision = targetRevision;
        if (disposed || c != session || !await Dialog("检查 RTT 通道", V(9, T(c.Hid.Serial, 14, true),
            Wrap(hint is uint addr ? $"文件给出的地址为 0x{addr:X8}，以实机内存为准。" : "在开发板报告的主内存中查找 RTT。"),
            Wrap("请退出其他调试器。只读检查，不修改开发板的读写位置。支持 STM32F103RC 和 STM32F407VE。", 13, Gold)), "只读检查") ||
            disposed || session != c || revision != targetRevision || listening) return;
        if (!MainWindow.FlashLease.Wait(0)) { Warn("调试接口正被其他窗口使用。"); return; }
        try
        {
            rttNote = "";
            LyLinkRtt? result = null;
            await Run(c, x =>
            {
                void Guard()
                {
                    if (disposed || c != session || LyLinkRoute.From(x.Client.ReadWireless()) is not { CanSend: true, Mac: null } ||
                        c.HasMeter && x.Client.ReadMeter().Tripped) throw new InvalidOperationException("设备连接或供电已变化。");
                }
                Guard();
                using var usb = LyLinkDapUsb.Open(c.Hid.Serial, 1800);
                var board = x.Client.ReadTargetInfo() ?? throw new InvalidOperationException("未检测到开发板。");
                var snap = LyLinkMemoryAccess.Read(usb, board, speed, Guard, CancellationToken.None);
                result = LyLinkRtt.Find(snap.Read(snap.Start, snap.Length), snap.Start, hint);
            }, "读取 RTT 状态");
            if (disposed || c != session || result == null) return;
            rttNote = $"{DateTime.Now:HH:mm:ss}  ·  0x{result.Address:X8}\nUp0 接收  {result.Up}    /    Down0 发送  {result.Down}";
            Render();
        }
        finally { MainWindow.FlashLease.Release(); }
    }

    async void CaptureStartup()
    {
        if (!TerminalTarget(out var c) || c == null) return;
        if (!listening || monitor.Paused || monitor.Last is not { Cursor: not null, Syncing: false, LineError: false } frame || !TapMatches(frame))
        { Warn("请先开始监听并确认当前通道正常。抓启动日志需要支持接收位置的新版设备固件。"); return; }
        LyLinkTargetInfo? found = mcu;
        if (found == null)
        {
            if (!await Dialog("识别开发板", Wrap("抓启动日志前需要通过 SWD 识别开发板。请先退出其他调试器。本步不复位。"), "识别")) return;
            await Run(c, x => found = x.Client.ReadTargetInfo(), "识别开发板");
        }
        if (disposed || session != c) return;
        if (found is not { } board) { Warn("未能识别开发板，请检查供电和调试线。"); return; }
        var original = monitor;
        int rev = targetRevision;
        if (!await Dialog("复位开发板并记录启动过程", V(9, T(board.Model + " · " + c.Hid.Serial, 14, true),
            Wrap("开发板会重新启动，可能影响正在运行的设备。请先确认可以安全重启。之前的接收记录将被替换。", 14, Gold)), "确认复位一次") ||
            disposed || session != c || targetRevision != rev || original != monitor || !listening || !TerminalTarget(out _)) return;
        if (!MainWindow.FlashLease.Wait(0)) { Warn("调试接口正在使用。"); return; }
        try
        {
            LyLinkTapFrame? start = null;
            await Run(c, x =>
            {
                if (disposed || targetRevision != rev || !listening || original != monitor ||
                    LyLinkRoute.From(x.Client.ReadWireless()) is not { CanSend: true, Mac: null } ||
                    c.HasMeter && x.Client.ReadMeter().Tripped || x.Client.ReadTargetInfo() != board)
                    throw new InvalidOperationException("开发板信息或供电已变化。");
                var lastFrame = x.Client.ReadTap(original.Last?.Cursor);
                if (lastFrame.Cursor == null || lastFrame.LineError || lastFrame.Syncing || lastFrame.Rtt != frame.Rtt ||
                    lastFrame.BaudRate != frame.BaudRate || lastFrame.Data.Length >= 480 || lastFrame.Dropped > 0)
                    throw new InvalidOperationException("通道已变化或接收积压，未复位。");
                x.Client.ResetTarget();
                start = lastFrame with { Data = [] };
            }, "重新启动开发板", true);
            if (disposed || session != c || start == null) return;
            monitor = new(); monitor.Accept(start);
            tapSearch = ""; rttNote = ""; tapLane = 0;
            Log("启动", "已请求复位，等待新的启动日志。");
            Render();
        }
        finally { MainWindow.FlashLease.Release(); }
    }
}
