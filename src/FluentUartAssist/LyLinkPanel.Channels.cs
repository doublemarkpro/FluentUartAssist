using FluentUartAssist.Core;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkWireless? radio;
    private string radioError = "", diagnostics = "";
    private LyLinkMonitor monitor = new();
    private bool listening;
    private long nextRadio, nextMeter;
    private string tapDraft = "";
    private string capturedRoute = "";
    private int tapFormat, sendFormat, ending;

    void Listening(bool value)
    {
        listening = value;
        if (!value) EndTuneTap();
        timer.Interval = TimeSpan.FromMilliseconds(value ? 75 : 220);
    }

    void ResetChannels()
    {
        radio = null;
        radioError = diagnostics = tapDraft = "";
        capturedRoute = "";
        monitor = new();
        nextRadio = nextMeter = 0;
        Listening(false);
    }

    LyLinkPeer? SelectedPeer => radio?.Peers.FirstOrDefault(p => p.Index == radio.ActiveIndex);

    static string NodeName(LyLinkPeer peer) => string.IsNullOrWhiteSpace(peer.Alias) ? $"从机 {peer.Index + 1}" : peer.Alias;
    static string StateName(LyLinkWirelessState state) => state switch
    {
        LyLinkWirelessState.Disabled => "未启用",
        LyLinkWirelessState.Unpaired => "未配对",
        LyLinkWirelessState.Pairing => "配对中",
        LyLinkWirelessState.PairedIdle => "已配对 · 等待连接",
        LyLinkWirelessState.Connected => "已连接",
        _ => "未知状态"
    };

    string RouteName => SelectedPeer is { Connected: true } peer ?
        $"{NodeName(peer)}  ·  {peer.Mac}" : radio?.State switch
        {
            LyLinkWirelessState.Disabled or LyLinkWirelessState.Unpaired => "本地探针",
            LyLinkWirelessState.PairedIdle => "无线从机未连接",
            LyLinkWirelessState.Pairing => "配对中",
            _ => "等待链路状态"
        };

    bool SetRadio(LyLinkWireless? value, string issue)
    {
        var prior = radio;
        bool changed = radioError != issue || (prior == null) != (value == null) ||
            prior != null && value != null && (prior with { Peers = value.Peers } != value || !prior.Peers.SequenceEqual(value.Peers));
        if (!changed) return false;
        radio = value;
        radioError = issue;
        if (value == null) diagnostics = "";
        if (issue.Length > 0) Log("无线", issue);
        if (prior is { State: LyLinkWirelessState.Connected, PeerTarget: true } &&
            value is { State: LyLinkWirelessState.Connected, PeerTarget: false })
            InvalidateDebug("无线从机已失去目标，请重新识别");
        if (prior != null && LyLinkRoute.From(prior) != LyLinkRoute.From(value))
        {
            InvalidateDebug("无线链路已变化");
            target = "";
            tapDraft = "";
            // An old cursor or typed command must not follow a newly selected target.
            if (listening)
            {
                Listening(false);
                monitor.Pause(false);
                error = "链路已变化，旁路已停止。可先导出上次记录，再确认目标并重新监听。";
                Log("旁路", error);
            }
        }
        if (value != null) Log("无线", $"{StateName(value.State)}  ·  {value.Peers.Length} 台已配对  ·  {RouteName}");
        return true;
    }

    static bool FeatureError(Exception ex) => ex is NotSupportedException or InvalidDataException or InvalidOperationException;

    async Task<bool> ReadChannels(Connection current)
    {
        bool redraw = false;
        long now = Environment.TickCount64;
        if (now >= nextRadio)
        {
            bool detail = page == 2 && visible;
            nextRadio = now + (HardwareBusy ? 400 : detail || listening || page == 3 ? 1050 : 3500);
            try
            {
                var value = await Task.Run(current.Client.ReadWireless);
                if (disposed || session != current) return false;
                redraw |= SetRadio(value, "") && (page != 1 || error.Length > 0);
                if (detail)
                {
                    try { diagnostics = await Task.Run(current.Client.ReadWirelessDiagnostics); }
                    catch (Exception e) when (FeatureError(e)) { diagnostics = ""; }
                }
            }
            catch (Exception e) when (FeatureError(e))
            {
                if (disposed || session != current) return false;
                redraw |= SetRadio(null, e.Message);
                nextRadio = now + 10000;
            }
        }
        if (!listening || disposed || session != current) return redraw;
        try
        {
            var cursor = monitor.Last?.Cursor;
            var frames = await Task.Run(() => LyLinkMonitor.ReadBurst(current.Client, cursor));
            if (disposed || session != current || !listening) return redraw;
            foreach (var frame in frames) redraw |= Ingest(frame);
        }
        catch (Exception e) when (FeatureError(e))
        {
            if (disposed || session != current) return false;
            Listening(false);
            error = "旁路已停止 · " + e.Message;
            Log("旁路", error);
            redraw = true;
        }
        return redraw;
    }

    bool Ingest(LyLinkTapFrame frame)
    {
        var previous = monitor.Last;
        monitor.Accept(frame);
        AcceptScopeTap(frame);
        AcceptTuneTap(frame);
        AcceptRtosTap(frame);
        bool changed = previous == null || frame.Rtt != previous.Rtt || frame.BaudRate != previous.BaudRate;
        if (changed) Log("旁路", frame.Rtt ? "当前通道 · RTT" : $"当前通道 · UART  {frame.BaudRate} Bd");
        if (frame.Dropped > 0) Log("旁路", $"探针报告丢失 {frame.Dropped} 字节。");
        if (frame.LineError && previous?.LineError != true) Log("旁路", "线路错误，请核对接线及波特率。");
        return page == 4 && (changed || frame.Dropped > 0 || frame.LineError != previous?.LineError);
    }

    async void ToggleTap()
    {
        if (disposed || busy || modal || session is not { } c) return;
        if (listening)
        {
            busy = true;
            await polling;
            busy = false;
            if (disposed || session != c) return;
            Listening(false);
            Log("旁路", "已停止监听，保留本次记录。");
            Render();
            return;
        }
        if (monitor.Counters.Count > 0 &&
            !await Dialog("开始新的监听", Wrap("上次监听的本地记录会被替换。如需保留，请先导出。"), "重新开始")) return;
        if (session != c || disposed) return;
        var expected = LyLinkRoute.From(radio);
        LyLinkTapFrame? first = null;
        await Run(c, x => first = x.Client.ReadTap(null), "读取旁路");
        if (disposed || c != session || first == null) return;
        if (expected != LyLinkRoute.From(radio)) { Warn("链路已变化，请核对当前目标后重新监听。"); return; }
        monitor = new();
        capturedRoute = RouteName;
        Ingest(first);
        Listening(true);
        nextRadio = 0;
        Render();
    }
}
