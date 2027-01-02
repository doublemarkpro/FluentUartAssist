using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    WireFormat LogFormat => tapFormat == 2 ? WireFormat.Hex : WireFormat.Text;
    Charset LogCharset => tapFormat == 1 ? Charset.Gbk : Charset.Utf8;

    FrameworkElement TapPage()
    {
        var start = Allow(Btn(listening ? "停止监听" : "开始监听", ToggleTap,
            listening ? "\uE71A" : "\uE768", listening ? "" : "blue"), !busy);
        var source = Badge("USB");
        var route = Link("抓启动日志", CaptureStartup);
        var summary = H(12, T("串口与 RTT", 17, true), source);
        var name = T(!listening && monitor.Counters.Count > 0 ? "上次记录  ·  " + capturedRoute : RouteName, 13, false, Muted);
        var tabs = Segments(["全部", "UART", "RTT"], tapLane, i => { tapLane = i; Render(); });
        var search = new TextBox { Text = tapSearch, PlaceholderText = "筛选接收和发送记录", MaxLength = 80 };
        AutomationProperties.SetName(search, "查找日志");
        var headBox = V(9, Between(V(6, summary, name), H(8, route, start)),
            Cols((-1, tabs), (1, Anchor(search, 9)), (-1, Link("快捷命令", TapLibrary))));
        if (tapLane == 2)
            headBox.Children.Add(Between(Wrap(rttNote == "" ? "读取开发板内存，检查 RTT 收发通道。" : rttNote, 12),
                H(4, Link("检查通道", () => InspectRtt(false)), Link("按 ELF 定位", () => InspectRtt(true)))));
        var head = Panel(headBox, 14);

        var mode = Mono("—", 18, Blue);
        var rate = Mono("—", 18);
        var received = Mono("0 B", 18);
        var sent = Mono("0 B", 18);
        var lostBytes = Mono("0 B", 18);
        var stats = Cols((1, V(4, Small(listening ? "当前通道" : "上次通道"), mode)), (1.1, V(4, Small("波特率"), rate)),
            (1.15, V(4, Small("接收 RX"), received)), (1, V(4, Small("发送 TX"), sent)), (1, V(4, Small("丢失"), lostBytes)));
        var status = T("", 13, false, Muted);
        var state = Small("");
        var channels = Segments(["UTF-8", "GBK", "HEX"], tapFormat, i => { tapFormat = i; Render(); });
        var pause = Btn(monitor.Paused ? "继续" : "暂停", () => { monitor.Pause(!monitor.Paused); Render(); },
            monitor.Paused ? "\uE768" : "\uE769", "flat");
        var clear = Btn("清屏", ClearTap, "\uE74D", "flat");
        var save = Btn("导出", ExportTap, "\uE74E");
        var buttons = H(3, pause, clear, save);
        var view = new TextBlock
        {
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new("Consolas"),
            FontSize = 14,
            LineHeight = 21,
            Foreground = B(Ink),
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(view, "UART 和 RTT 监听记录");
        var empty = Center(V(9, Center(I("\uE756", 25, Muted)), Center(T(listening ? "等待目标输出" : "监听 UART 或 RTT 日志", 16, true)),
            Center(Small(listening ? "已接入调试器，收到数据后将自动显示。" : "通过 HID 读取调试器日志，无需打开串口。"))));
        var scroll = new ScrollViewer
        {
            Content = view,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MinHeight = 185
        };
        var surface = new Grid { Children = { scroll, empty } };
        var console = Box(surface, dark ? "191D23" : "F7F9FC", 13, 7, Line);
        var footer = Between(status, state);
        long lastId = -1, drawAfter = 0;
        search.TextChanged += (_, _) => { tapSearch = search.Text; lastId = -1; if (search.IsLoaded) foreach (var update in refresh.ToArray()) update(); };
        var edit = new TextBox
        {
            Text = tapDraft,
            PlaceholderText = sendFormat == 1 ? "例如 41 54 0D 0A" : "输入发送内容",
            MaxLength = 1024,
            IsEnabled = !busy,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(edit, "监听发送内容");
        edit.TextChanged += (_, _) => { if (edit.IsLoaded && !disposed) tapDraft = edit.Text; };
        var txMode = Select("发送格式", ["UTF-8", "HEX"], sendFormat,
            i => { sendFormat = i; Render(); }, 96);
        var suffix = Select("发送结束符", ["无结尾", "CRLF", "LF", "CR"], ending,
            i => { ending = i; Render(); }, 95);
        var send = Btn("发送", SendTap, "\uE724", "blue");
        var compose = Cols((-1, txMode), (1, Anchor(edit, 8, 0, 8)), (-1, suffix), (-1, Anchor(send, 8)));
        var help = Wrap("", 12);
        var sendPanel = Panel(V(8, compose, help), 14);
        refresh.Add(() =>
        {
            var f = monitor.Last;
            var counters = monitor.Counters;
            mode.Text = f == null ? "—" : f.Rtt ? "RTT" : "UART";
            rate.Text = f == null || f.Rtt || f.BaudRate == 0 ? "—" : f.BaudRate.ToString();
            received.Text = $"{counters.Rx:N0} B";
            sent.Text = $"{counters.Tx:N0} B";
            lostBytes.Text = $"{monitor.Dropped:N0} B";
            lostBytes.Foreground = B(monitor.Dropped > 0 ? Gold : Ink);
            string info = !listening ? "未监听" : f?.LineError == true ? "线路错误" : f?.Syncing == true ? "同步波特率中" :
                monitor.Paused ? "显示已暂停，仍在接收" : f?.AutoBaud == true ? "监听中 · 自动波特率" : "监听中";
            status.Text = info;
            status.Foreground = B(!listening ? Muted : f?.LineError == true ? Red : monitor.Paused ? Gold : Green);
            state.Text = f == null ? "不占用 COM 口" : (f.Cursor != null ? "独立读取" : "旧版接口") +
                (monitor.InitialBytes > 0 ? $"  ·  首读 {monitor.InitialBytes:N0} B（可能含缓存）" : "") +
                (counters.Evicted > 0 ? $"  ·  已轮换 {counters.Evicted:N0} 条" : "") + "  ·  最近 512 KiB";
            pause.IsEnabled = listening || monitor.Paused;
            clear.IsEnabled = counters.Count > 0;
            save.IsEnabled = (monitor.Paused ? monitor.Snapshot().Log.State : counters).Count > 0;
            send.IsEnabled = TapMatches(f) && !busy && listening && f is { Syncing: false, LineError: false } &&
                !monitor.Paused && LyLinkRoute.From(radio)?.CanSend == true;
            help.Text = listening && !TapMatches(f) ? "当前实际通道与选中视图不同，不能发送。LY-Link 将根据开发板自动切换。" : !listening ? "通道由调试器自动切换。开始监听并确认目标后可发送。" :
                LyLinkRoute.From(radio)?.CanSend != true ? "当前目标未确认，仅可接收。请先在无线管理中核对连接状态。" :
                monitor.Paused ? "继续显示后可发送。" : f is { Syncing: true } or { LineError: true } ?
                "请等待同步完成并检查线路。" : "单次最多 256 字节，发送前会确认目标和通道。";
            if (lastId >= 0 && (monitor.Paused || lastId == counters.LastId || Environment.TickCount64 < drawAfter)) return;
            var snapshot = monitor.Snapshot();
            lastId = snapshot.Log.State.LastId;
            drawAfter = Environment.TickCount64 + 160;
            empty.Visibility = snapshot.Log.State.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            string text = snapshot.Format(LogFormat, LogCharset, tapFormat == 2 ? 4096 : 12288,
                tapLane == 0 ? null : tapLane == 1 ? "UART" : "RTT");
            if (tapSearch.Length > 0)
                text = string.Join("\n", text.Split('\n').Where(l => l.Contains(tapSearch, StringComparison.OrdinalIgnoreCase)));
            view.Text = text.Length == 0 && counters.Count > 0 ? "当前视图没有匹配的记录。" : text;
            view.TextHighlighters.Clear();
            if (tapSearch.Length > 0 && text.Length > 0)
            {
                var high = new Microsoft.UI.Xaml.Documents.TextHighlighter { Background = B(Soft), Foreground = B(Blue) };
                for (int at = 0; at <= text.Length - tapSearch.Length && high.Ranges.Count < 300;)
                {
                    int i = text.IndexOf(tapSearch, at, StringComparison.OrdinalIgnoreCase);
                    if (i < 0) break;
                    high.Ranges.Add(new Microsoft.UI.Xaml.Documents.TextRange { StartIndex = i, Length = tapSearch.Length });
                    at = i + tapSearch.Length;
                }
                view.TextHighlighters.Add(high);
            }
            if (view.Text.Length > 0) scroll.DispatcherQueue.TryEnqueue(() =>
            {
                if (scroll.IsLoaded) scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            });
        });
        var area = Rows((-1, stats), (-1, Anchor(Rule(), 0, 12, 0, 10)),
            (-1, Between(Left(channels), buttons)), (1, Anchor(console, 0, 10, 0, 8)), (-1, footer));
        return Rows((-1, head), (1, Anchor(Panel(area, 15), 0, 12, 0, 12)), (-1, sendPanel));
    }

    async void ClearTap()
    {
        var original = monitor;
        if (!await Dialog("清空本地记录", Wrap("将清除本次接收、发送记录及计数。不会清空调试器缓存，也不会复位目标板。"), "清空") ||
            disposed || original != monitor) return;
        monitor.Clear();
        Render();
    }

    async void SendTap()
    {
        if (HardwareBusy) { Warn("正在使用 SWD，请先停止变量追踪再发送。"); return; }
        if (busy || modal || disposed || session is not { } c || !listening || monitor.Paused ||
            monitor.Last is not { } mode || !TapMatches(mode) || LyLinkRoute.From(radio) is not { CanSend: true } route) return;
        var original = monitor;
        var packet = Packet.Create(tapDraft, sendFormat == 1 ? WireFormat.Hex : WireFormat.Text, (LineEnding)ending);
        if (packet.Error != null || packet.Bytes.Length is 0 or > 256)
        {
            Warn(packet.Error ?? "请输入 1 至 256 字节的内容，含结束符。");
            return;
        }
        var bytes = packet.Bytes;
        var content = Sized(V(10, T(RouteName, 14, true), Small((mode.Rtt ? "RTT" : $"UART  ·  {mode.BaudRate} Bd") +
            $"  ·  {bytes.Length} 字节（含结束符）"),
            new ScrollViewer { Content = Wrap(Packet.FormatHex(bytes), 13, Ink), MaxHeight = 145 },
            Wrap("将直接向当前目标发送以上字节。请确认命令内容及设备。", 13, Gold)), 410);
        if (!await Dialog("确认监听发送", content, "发送一次") || disposed || c != session || original != monitor || !listening) return;
        LyLinkTapFrame? pending = null;
        int sent = -1;
        await Run(c, x =>
        {
            sent = LyLinkMonitor.SendChecked(x.Client, route, mode, original.Last?.Cursor, bytes, out pending);
            if (sent != bytes.Length) throw new InvalidOperationException($"调试器仅确认了 {sent} / {bytes.Length} 字节。");
        }, "监听发送", true);
        if (disposed || c != session || monitor != original) return;
        if (pending != null) Ingest(pending);
        if (sent > 0) monitor.Sent(sent, bytes, mode.Rtt);
        if (sent == bytes.Length) tapDraft = "";
        Render();
    }

    async void ExportTap()
    {
        if (disposed || modal || XamlRoot == null) return;
        var snapshot = monitor.Snapshot();
        if (snapshot.Log.State.Count == 0) return;
        var encoding = LogCharset;
        var format = LogFormat;
        modal = true;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"LY-Link-log-{DateTime.Now:yyyyMMdd-HHmmss}",
                DefaultFileExtension = ".txt"
            };
            picker.FileTypeChoices.Add("当前格式 · 文本日志", new[] { ".txt" });
            picker.FileTypeChoices.Add("原始接收字节", new[] { ".bin" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            {
                if (snapshot.Log.Entries.All(x => x.Direction != Direction.RX)) throw new IOException("没有可导出的接收字节。");
                await using var output = File.Create(path);
                await TrafficLog.ExportAsync(output, snapshot.Log.Entries, format, true, encoding);
            }
            else if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                string prefix = $"LY-Link   RX {snapshot.Log.State.Rx} B   TX {snapshot.Log.State.Tx} B   丢失 {snapshot.Dropped} B\r\n";
                await File.WriteAllTextAsync(path, prefix + await Task.Run(() => snapshot.Format(format, encoding)), new UTF8Encoding(true));
            }
            else throw new IOException("请选择 .txt 或 .bin 文件。");
            if (!disposed) { Log("导出", "监听日志 · " + System.IO.Path.GetFileName(path)); Render(); }
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); }
        finally { modal = false; }
    }
}
