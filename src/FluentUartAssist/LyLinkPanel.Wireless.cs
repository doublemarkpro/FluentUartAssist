using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    string Diag(string name)
    {
        string key = name + "=";
        foreach (string token in diagnostics.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (token.StartsWith(key, StringComparison.Ordinal)) return token[key.Length..];
        return "—";
    }

    void RefreshRadio()
    {
        nextRadio = 0;
        if (session != null && polling.IsCompleted && !busy) polling = ReadFrame(session);
    }

    FrameworkElement WirelessPage()
    {
        var reload = Allow(Btn("刷新", RefreshRadio, "\uE72C"), !busy);
        if (radio is not { } info)
            return Panel(Center(V(12, Center(I("\uE701", 32, Blue)), Center(T("无线管理", 19, true)),
                Center(Wrap(radioError.Length > 0 ? radioError : "正在读取配对列表…")), Center(reload))), 25);
        bool linked = info.State == LyLinkWirelessState.Connected;
        bool pairing = info.State == LyLinkWirelessState.Pairing;
        bool editable = !busy && !pairing && info.State != LyLinkWirelessState.Disabled &&
            info.Role != LyLinkWirelessRole.Remote && Enum.IsDefined(info.State) && Enum.IsDefined(info.Role);
        var active = SelectedPeer;
        var state = linked ? Live(StateName(info.State)) : Badge(StateName(info.State), pairing ? Blue : Muted, pairing ? Soft : Bg, true);
        string role = info.Role switch
        {
            LyLinkWirelessRole.Host => "无线主机",
            LyLinkWirelessRole.Remote => "无线从机",
            _ => "本机"
        };
        FrameworkElement Node(string glyph, string name, string detail, bool available)
        {
            var icon = Sized(Box(Center(I(glyph, 22, available ? Blue : Muted)), available ? Soft : Bg, 0, 10), 46, 46);
            var label = Middle(V(4, T(name, 16, true, available ? Ink : Muted), Small(detail)));
            return Cols((-1, Anchor(icon, 0, 0, 12)), (1, label));
        }
        var host = Node("\uE71B", "LY-Link", $"{role}  ·  USB  ·  {session!.Device.Port ?? "HID"}", true);
        var peerNode = Node("\uE701", active == null ? "未选择从机" : NodeName(active),
            active?.Mac ?? "配对后选择设备", linked);
        string color = linked ? Green : Line;
        var link = Cols((-1, Dot(color)), (1, new Border { Height = 2, Background = B(color) }), (-1, Dot(color)));
        var db = Mono("—", 14, linked ? Green : Muted);
        var signal = H(2);
        signal.VerticalAlignment = VerticalAlignment.Bottom;
        for (int i = 0; i < 4; i++)
            signal.Children.Add(new Border { Height = 5 + 4 * i, Width = 4, CornerRadius = new(1), VerticalAlignment = VerticalAlignment.Bottom });
        var signalText = H(8, signal, db);
        var middle = V(6, Center<FrameworkElement>(linked ? signalText : Small(pairing ? "等待配对" : "未连接")), link,
            Center(Small(linked ? "BLE" : "无线链路")));
        refresh.Add(() =>
        {
            int level = 0;
            db.Text = "—";
            if (linked && int.TryParse(Diag("rssi"), out int rssi) && rssi is < 0 and >= -127)
            {
                level = rssi >= -55 ? 4 : rssi >= -68 ? 3 : rssi >= -80 ? 2 : 1;
                db.Text = $"{rssi} dBm";
            }
            for (int i = 0; i < signal.Children.Count; i++)
                ((Border)signal.Children[i]).Background = B(i < level ? level >= 3 ? Green : Gold : Line);
        });
        var path = Cols((1, host), (.85, Anchor(Middle(middle), 12, 0, 24)), (1, peerNode));
        var viewTap = Btn("查看监听", () => { page = 3; Render(); }, "\uE8A7", "link");
        var details = Btn("链路诊断", () => ShowDiagnostics(), "\uE9D9", "flat");
        var banner = V(16, Between(H(10, T("无线链路", 17, true), state), H(5, details, reload)),
            Anchor(path, 0, 1, 0, 4), Rule());
        var indicators = H(tight ? 8 : 18,
            Small("远端目标  " + (!linked ? "—" : info.PeerTarget ? "已连接" : "未检测到")),
            Small("远端 USB  " + (!linked ? "—" : info.PeerUsb ? "已连接" : "未连接")),
            Small("通道  " + (!linked ? "—" : info.PeerRtt ? "RTT" : "UART")));
        banner.Children.Add(Between(indicators, viewTap));
        var pair = Allow(Btn(pairing ? "取消配对" : "配对新从机",
            () => WirelessAction(pairing ? LyLinkWirelessAction.Cancel : LyLinkWirelessAction.Pair),
            pairing ? "\uE711" : "\uE710", "blue"), pairing ? !busy : editable && info.Peers.Length < 8);
        var list = V(0, Anchor(Between(H(9, T("已配对的从机", 16, true), Small($"{info.Peers.Length} / 8")), pair), 18, 14, 18, 14));
        if (pairing)
            list.Children.Add(Box(Wrap("请让另一台 LY-Link 进入配对模式并靠近主机。配对窗口约 30 秒，成功后列表会自动更新。", 13, Blue), Soft, 14));
        if (info.Peers.Length == 0)
            list.Children.Add(Anchor(Center(V(12, Center(I("\uE701", 24, Muted)), Small("还没有已配对的设备"))), 0, 34, 0, 38));
        foreach (var peer in info.Peers)
        {
            bool current = peer.Connected && linked && peer.Index == info.ActiveIndex;
            var rowTitle = V(4, T(NodeName(peer), 15, true, current ? Blue : Ink), Mono(peer.Mac, 13, Muted));
            if (!current && peerSeen.TryGetValue(peer.Mac, out var seen))
                rowTitle.Children.Add(Small($"上次在线 {seen:HH:mm:ss}"));
            var rowState = current ? Live("已连接") : Badge(peer.Active ? "已选中" : "已配对", Muted, Bg);
            string label = current ? "断开" : linked ? "切换" : "连接";
            var select = Allow(Btn(label, () => WirelessAction(current ? LyLinkWirelessAction.Disconnect :
                LyLinkWirelessAction.Select, peer), "", current ? "" : "link", label + " " + NodeName(peer)),
                editable && info.State is LyLinkWirelessState.Connected or LyLinkWirelessState.PairedIdle);
            var rename = Allow(Btn("", () => WirelessAction(LyLinkWirelessAction.Rename, peer), "\uE70F", "flat",
                "重命名 " + NodeName(peer)), editable);
            var remove = Allow(Btn("", () => WirelessAction(LyLinkWirelessAction.Remove, peer), "\uE74D", "flat",
                "移除 " + NodeName(peer)), editable && !peer.Connected && !current);
            var actions = H(8, select, rename, remove);
            var row = Cols((1, rowTitle), (.65, Left(rowState)), (-1, actions));
            list.Children.Add(Rule());
            list.Children.Add(Box(Anchor(row, 18, 14, 18, 14), current ? Soft : Card, 0, 5));
        }
        var note = info.Role == LyLinkWirelessRole.Remote ? "当前调试器为无线从机，请在主机管理配对。" :
            "断开无线连接会保留配对记录。移除前请先断开对应从机。";
        var summary = V(12, Panel(banner, 18), Panel(list, 0),
            Anchor(H(9, I("\uE946", 15, Muted), Small(note)), 4, 2));
        var historyBox = V(6, T("最近的连接变化", 14, true));
        foreach (var e in events.Where(e => e.Kind == "无线").Take(5))
            historyBox.Children.Add(Wrap($"{e.At:HH:mm:ss}   {e.Text}", 12));
        if (historyBox.Children.Count > 1) summary.Children.Add(Panel(historyBox, 13));
        return summary;
    }

    async void ShowDiagnostics()
    {
        var text = Wrap(diagnostics.Length > 0 ? diagnostics : "调试器暂未返回无线诊断信息。", 14, Ink);
        text.IsTextSelectionEnabled = true;
        text.FontFamily = new("Consolas");
        await Dialog("无线链路诊断", Sized(V(12, T(RouteName, 15, true), Rule(), text, Small("来自调试器的当前快照")), 400));
    }

    async void WirelessAction(LyLinkWirelessAction action, LyLinkPeer? peer = null)
    {
        if (HardwareBusy) { Warn("请先停止变量追踪，再变更无线连接。"); return; }
        if (busy || modal || session is not { } c || radio is not { } snapshot) return;
        var (title, help, ok) = action switch
        {
            LyLinkWirelessAction.Pair => ("配对新从机", "主机将打开约 30 秒的配对窗口，可能中断当前链路。请让另一台未配对的 LY-Link 进入配对模式并靠近主机。", "开始配对"),
            LyLinkWirelessAction.Cancel => ("取消配对", "结束当前配对窗口，保留已有配对记录。", "结束配对"),
            LyLinkWirelessAction.Select => ("切换无线目标", "串口和调试请求将转往所选从机。请先结束当前调试和烧录。", "连接从机"),
            LyLinkWirelessAction.Disconnect => ("断开无线连接", "当前串口透传及调试可能中断，配对记录会保留。", "断开无线"),
            LyLinkWirelessAction.Rename => ("重命名从机", "名称将写入调试器，最多 15 个 UTF-8 字节。", "保存名称"),
            _ => ("移除已配对的从机", "将从调试器移除此配对记录。若要重新使用，需要再次配对。", "移除")
        };
        var body = Sized(V(10, T("主机  ·  " + c.Hid.Serial, 14, true)), 390);
        if (peer != null) body.Children.Add(Mono($"{NodeName(peer)}  ·  {peer.Mac}", 14));
        body.Children.Add(Wrap(help, 14, Ink));
        if (monitor.Last != null && action is not (LyLinkWirelessAction.Rename or LyLinkWirelessAction.Remove))
            body.Children.Add(Wrap("连接变化时会停止监听，已有记录可在重新监听前导出。", 13, Gold));
        TextBox? edit = null;
        if (action == LyLinkWirelessAction.Rename && peer != null)
        {
            edit = new TextBox { Header = "从机名称", Text = peer.Alias, MaxLength = 15, PlaceholderText = "输入设备名称" };
            var count = Small("");
            void UpdateCount() => count.Text = $"{Encoding.UTF8.GetByteCount(edit.Text.Trim())} / 15 字节";
            edit.TextChanged += (_, _) => UpdateCount();
            UpdateCount();
            body.Children.Add(edit);
            body.Children.Add(count);
        }
        if (!await Dialog(title, body, ok) || session != c || disposed) return;
        string? alias = edit?.Text.Trim();
        if (edit != null && alias == peer?.Alias) return;
        LyLinkWireless? result = null;
        var chosen = action == LyLinkWirelessAction.Disconnect ? null : peer;
        await Run(c, x => result = x.Client.ApplyWireless(action, snapshot, chosen, alias), title, true);
        if (session != c || disposed) return;
        nextRadio = 0;
        if (result != null) SetRadio(result, "");
        Render();
    }
}
