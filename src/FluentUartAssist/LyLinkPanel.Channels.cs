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

    // Automatic readers share one HID cursor. A manually opened terminal keeps its own lifetime.
    private bool captureListening;
    private bool HasCaptureReader => scopeRunning && scopeSource == 1 || tuneReal && tuneActive ||
        rtosTasks.Running && rtosTasks.Source == 0 || rtosTrace.Running && rtosTrace.Source == 0;

    void ReleaseCapture()
    {
        if (!captureListening || HasCaptureReader || !listening) return;
        Listening(false);
        Log("接收", "本页已停止接收，已释放监听。");
    }

    async Task<bool> StartCapture(int owner, bool wiredOnly)
    {
        if (disposed || page != owner || busy || modal) return false;
        if (session is not { } c) { Warn("在本页顶部选择 LY-Link 并点「连接」，再开始接收。"); return false; }
        if (HardwareBusy || PinsInUse || RequiresWait || Meter?.Tripped == true)
        { Warn("请先结束占用引脚的操作，并检查开发板供电。"); return false; }
        if (!listening)
        {
            if (!captureListening && monitor.Counters.Count != 0 &&
                !await Dialog("开始接收", Wrap("这次接收会替换上次串口监听的原始记录。需要保留时请先导出。"), "继续")) return false;
            if (disposed || session != c || page != owner || busy || listening) return false;
            var expected = LyLinkRoute.From(radio);
            LyLinkTapFrame? first = null;
            LyLinkWireless? checkedRadio = null;
            await Run(c, x =>
            {
                checkedRadio = x.Client.ReadWireless();
                var route = LyLinkRoute.From(checkedRadio);
                if (route is not { CanSend: true } || expected != null && route != expected)
                    throw new InvalidOperationException("设备连接已变化，请核对 LY-Link 和开发板后重试。");
                if (wiredOnly && route.Mac != null)
                    throw new InvalidOperationException("请使用 USB 直连开发板一侧的 LY-Link。");
                first = x.Client.ReadTap(null);
            }, "连接数据源");
            if (disposed || session != c || first == null || page != owner) return false;
            SetRadio(checkedRadio, "");
            monitor = new();
            capturedRoute = RouteName;
            Ingest(first);
            captureListening = true;
            Listening(true);
            nextRadio = 0;
        }
        if (LyLinkRoute.From(radio) is not { CanSend: true } current || wiredOnly && current.Mac != null ||
            monitor.Last is not { Syncing: false, LineError: false } || Meter?.Tripped == true)
        {
            ReleaseCapture();
            Warn("数据源尚未就绪，请检查接线、波特率和当前连接方式。");
            return false;
        }
        return true;
    }

    void Listening(bool value)
    {
        listening = value;
        if (!value) { captureListening = false; EndTuneTap(); }
        timer.Interval = TimeSpan.FromMilliseconds(value ? 75 : 220);
    }

    void ResetChannels()
    {
        radio = null;
        radioError = diagnostics = tapDraft = rttNote = "";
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
            LyLinkWirelessState.Disabled or LyLinkWirelessState.Unpaired => "本地 LY-Link",
            LyLinkWirelessState.PairedIdle => "无线从机未连接",
            LyLinkWirelessState.Pairing => "配对中",
            _ => "等待链路状态"
        };

    bool SetRadio(LyLinkWireless? value, string issue)
    {
        if (value != null)
            foreach (var peer in value.Peers)
            {
                knownIds.Add(peer.Mac);
                if (peer.Connected) peerSeen[peer.Mac] = DateTime.Now;
            }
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
            InvalidateDebug("无线连接已变化");
            target = "";
            rttNote = tapDraft = "";
            // An old cursor or typed command must not follow a newly selected target.
            if (listening)
            {
                Listening(false);
                monitor.Pause(false);
                error = "连接已变化，接收已停止。可先导出上次记录，再确认目标并重新监听。";
                Log("监听", error);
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
            error = "接收已停止 · " + e.Message;
            Log("监听", error);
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
        if (changed) Log("监听", frame.Rtt ? "当前通道 · RTT" : $"当前通道 · UART  {frame.BaudRate} Bd");
        if (frame.Dropped > 0) Log("监听", $"调试器报告丢失 {frame.Dropped} 字节。");
        if (frame.LineError && previous?.LineError != true) Log("监听", "线路错误，请核对接线及波特率。");
        return page == 4 && (changed || frame.Dropped > 0 || frame.LineError != previous?.LineError);
    }

    async void ToggleTap()
    {
        if (disposed || busy || modal || session is not { } c) return;
        if (listening)
        {
            if (HasCaptureReader && !await Dialog("停止接收", Wrap("仍有工具正在使用这路数据，停止后将保留已采集的记录。"), "停止接收")) return;
            if (disposed || session != c || !listening) return;
            busy = true;
            await polling;
            busy = false;
            if (disposed || session != c) return;
            Listening(false);
            Log("监听", "已停止监听，保留本次记录。");
            Render();
            return;
        }
        if (monitor.Counters.Count > 0 &&
            !await Dialog("开始新的监听", Wrap("上次监听的本地记录会被替换。如需保留，请先导出。"), "重新开始")) return;
        if (session != c || disposed) return;
        var expected = LyLinkRoute.From(radio);
        LyLinkTapFrame? first = null;
        await Run(c, x => first = x.Client.ReadTap(null), "读取监听");
        if (disposed || c != session || first == null) return;
        if (expected != LyLinkRoute.From(radio)) { Warn("连接已变化，请核对当前目标后重新监听。"); return; }
        monitor = new();
        capturedRoute = RouteName;
        Ingest(first);
        Listening(true);
        nextRadio = 0;
        Render();
    }
}
