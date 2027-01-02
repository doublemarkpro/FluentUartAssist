using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkTune tune = new();
    private readonly DispatcherTimer tuneClock = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private LyLinkMonitor? tuneMonitor;
    private LyLinkRoute? tuneRoute;
    private Connection? tuneConnection;
    private bool tuneReal, tuneActive, tuneSending, tuneRtt;
    private uint tuneBaud;
    private long tuneInitial;
    private int tuneRevision, tuneTarget, tuneDemoSpeed = 600, tuneDemoTrim, tunePageIndex;
    private string tuneName = "", tuneDraft = "", tuneOrigin = "", tuneNote = "";
    private bool TuneRunning => tuneSending || tuneActive && tune.Result == LyLinkTuneResult.Pending;
    private bool TuneHasData => tune.Count > 0;
    private bool TuneIdle => !busy && !disposed && !modal && !Tracing && !FlashRunning && !TuneRunning;

    private void CancelTune()
    {
        tuneClock.Stop();
        tuneClock.Tick -= TuneTick;
        tuneActive = false;
        tuneMonitor = null;
        tuneConnection = null;
        tune.Authorize(false);
    }

    private void EndTuneTap()
    {
        if (tuneReal && tuneActive) StopTune("数据监听已停止，参数已冻结。");
    }

    private void StopTune(string reason)
    {
        if (tune.Result == LyLinkTuneResult.Pending) tune.Expire(Environment.TickCount64 + LyLinkTune.FreshMs);
        CancelTune();
        ReleaseCapture();
        tuneNote = reason;
        if (!disposed && page == 19 && !busy) Render();
    }

    private bool TuneBound => tuneActive && tuneConnection != null && tuneConnection == session && tuneMonitor == monitor &&
        listening && tuneRoute == LyLinkRoute.From(radio) && tuneTarget == targetRevision &&
        Meter?.Tripped != true && monitor.Last is { } frame && frame.Rtt == tuneRtt && frame.BaudRate == tuneBaud;

    private void AcceptTuneTap(LyLinkTapFrame frame)
    {
        if (!tuneActive || !tuneReal) return;
        if (!TuneBound) { StopTune("目标、链路或波特率已变化，请重新接收。"); return; }
        if (frame.LineError || frame.Syncing || frame.Dropped != 0 || monitor.InitialBytes != tuneInitial)
        {
            tuneInitial = monitor.InitialBytes;
            tune.Discontinuity();
            tuneNote = "接收数据不完整或包含旧记录。等待新的完整参数行。";
            return;
        }
        long count = tune.Count;
        tune.Feed(frame.Data, Environment.TickCount64);
        if (tune.Count > count) tuneNote = "";
    }

    private void FeedTuneDemo()
    {
        double demand = (Environment.TickCount64 / 2000 % 2) == 0 ? tuneDemoSpeed : 0;
        tuneResponse += (demand - tuneResponse) * .28;
        int speedValue = (int)Math.Round(tuneResponse + 2 * Math.Sin(Environment.TickCount64 / 450d));
        string lines = FormattableString.Invariant($"@LY1,V,demand,{(int)demand}\n@LY1,V,speed,{speedValue}\r\n@LY1,V,setpoint,{tuneDemoSpeed},0,2000\n@LY1,V,trim,{tuneDemoTrim},-100,100\n@LY1,V,temp_x10,253\n");
        tune.Feed(Encoding.ASCII.GetBytes(lines), Environment.TickCount64);
    }

    private async void StartTune()
    {
        if (!TuneIdle || tuneActive) return;
        string origin = "模拟串口";
        if (tuneReal)
        {
            if (!await StartCapture(19, false)) return;
            var route = LyLinkRoute.From(radio);
            if (session == null || !listening || route is not { CanSend: true } ||
                monitor.Last is not { LineError: false, Syncing: false } frame || Meter?.Tripped == true)
            { Warn("请检查 LY-Link 连接和开发板供电。"); return; }
            tuneMonitor = monitor;
            tuneInitial = monitor.InitialBytes;
            tuneConnection = session;
            tuneRtt = frame.Rtt;
            tuneBaud = frame.BaudRate;
            tuneRoute = route;
            tuneTarget = targetRevision;
            origin = $"{session.Hid.Serial}  ·  {RouteName}  ·  " + (tuneRtt ? "RTT" : $"UART {tuneBaud} Bd");
        }
        tune = new();
        tuneActive = true;
        tuneOrigin = origin;
        tunePageIndex = 0;
        tuneName = tuneDraft = tuneNote = error = "";
        if (tuneReal) tune.Discontinuity();
        else
        {
            tuneDemoSpeed = 600;
            tuneDemoTrim = 0;
            FeedTuneDemo();
            tuneName = "setpoint";
        }
        tuneClock.Tick += TuneTick;
        tuneClock.Start();
        StateChanged?.Invoke();
        Render();
    }

    private void TuneTick(object? sender, object args)
    {
        if (disposed || !tuneActive) return;
        if (tuneReal && !TuneBound) { StopTune("原会话不再有效，参数已冻结。"); return; }
        if (!tuneReal) FeedTuneDemo();
        tune.Expire(Environment.TickCount64);
        if (page != 19 || !visible || modal || busy) return;
        if (tuneRevision != tune.Revision) Render();
        else foreach (var update in refresh) update();
    }

    private async void SendTune()
    {
        if (!TuneIdle || !tuneActive || page != 19) return;
        var owner = tune;
        var real = tuneReal;
        LyLinkTuneWrite request;
        try
        {
            if (!int.TryParse(tuneDraft, out int value)) throw new ArgumentException("请输入有效的 32 位有符号整数。");
            request = owner.Prepare(tuneName, value, Environment.TickCount64);
        }
        catch (Exception e) { Warn(e.Message); return; }
        var body = Sized(V(10, Wrap(tuneOrigin, 13), T(request.Prior.Name, 16, true),
            Mono($"{request.Prior.Value}  →  {request.Value}     [{request.Prior.Range}]"),
            Mono(request.Command.TrimEnd() + "\\n", 13, Blue),
            Wrap(real ? "此命令可立即改变设备行为。请确认连接的是可信目标，且参数变更在允许范围内。" :
                "本次仅更新模拟变量。", 13, real ? Gold : Muted)), 387);
        if (!await Dialog(real ? "确认写入目标参数" : "确认模拟调参", body, "发送一次") ||
            !TuneIdle || !tuneActive || owner != tune || real != tuneReal || page != 19) return;

        busy = tuneSending = true;
        error = tuneNote = "";
        bool attempted = false;
        try
        {
            await polling;
            if (disposed || !tuneActive) return;
            if (real)
            {
                var c = tuneConnection;
                if (c == null || !TuneBound || tuneRoute == null || monitor.Last?.Cursor is not uint cursor ||
                    monitor.Paused || HardwareBusy || FlashRunning)
                    throw new InvalidOperationException("未获得有效的最新接收位置，或当前无法发送。");
                var expected = tuneRoute;
                var pending = await Task.Run(() =>
                {
                    if (LyLinkRoute.From(c.Client.ReadWireless()) != expected)
                        throw new InvalidOperationException("无线连接已变化。");
                    return c.Client.ReadTap(cursor);
                });
                if (disposed || c != session || monitor != tuneMonitor) return;
                // First accept all newer V lines. A changed range or value invalidates the preview.
                Ingest(pending);
                if (!TuneBound || owner != tune || pending.Dropped != 0 || pending.Cursor == null ||
                    pending.LineError || pending.Syncing || pending.Data.Length >= 480)
                    throw new InvalidOperationException("通道有积压、缺口或状态变化，请等待新样本后重试。");
                byte[] bytes = owner.Validate(request, Environment.TickCount64);
                var sample = owner.Get(request.Prior.Name)!;
                int accepted = await Task.Run(() =>
                {
                    if (LyLinkRoute.From(c.Client.ReadWireless()) != expected || disposed || c != session)
                        throw new InvalidOperationException("发送前链路发生变化。");
                    if (!sample.Fresh(Environment.TickCount64))
                        throw new InvalidOperationException("目标参数已过期。");
                    attempted = true;
                    return c.Client.SendTap(bytes);
                });
                if (disposed || !TuneBound || owner != tune) return;
                if (accepted > 0) monitor.Sent(accepted, bytes, tuneRtt);
                owner.Sent(request, accepted, Environment.TickCount64);
            }
            else
            {
                var bytes = owner.Validate(request, Environment.TickCount64);
                owner.Sent(request, bytes.Length, Environment.TickCount64);
                if (request.Prior.Name == "setpoint") tuneDemoSpeed = request.Value;
                if (request.Prior.Name == "trim") tuneDemoTrim = request.Value;
                FeedTuneDemo();
            }
            tuneDraft = request.Value.ToString();
            Log("实时调参", $"{tuneOrigin} · {owner.Feedback}");
        }
        catch (Exception ex)
        {
            if (disposed) return;
            if (real) StopTune("请重新接收并核对设备。");
            error = ex.Message + (attempted ? " 发送结果未确认，不会自动重试。" : " 未发送命令。");
            Log("实时调参", error);
            if (real && ex is IOException or TimeoutException) End(error, true);
        }
        finally
        {
            busy = tuneSending = false;
            if (!disposed) Render();
        }
    }

    private async void ExportTune()
    {
        if (!TuneIdle || !TuneHasData || XamlRoot == null) return;
        modal = true;
        try
        {
            var save = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"LY-Link-Tune-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".csv" };
            save.FileTypeChoices.Add("参数记录", new[] { ".csv" });
            if (await save.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 CSV 文件。");
            await File.WriteAllTextAsync(path, tune.Csv(), new UTF8Encoding(true));
            if (!disposed) Log("实时调参", "已导出参数记录 · " + System.IO.Path.GetFileName(path));
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); }
        finally { modal = false; Render(); }
    }
}
