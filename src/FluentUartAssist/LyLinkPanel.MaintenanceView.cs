using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    FrameworkElement MaintenancePage()
    {
        var device = session?.Device ?? devices.ElementAtOrDefault(selected);
        var firmware = session?.Version;
        var installed = FluentUartAssist.Core.LyLinkFirmware.ParseVersion(firmware ?? "");
        string status = catalog == null ? "尚未检查" : installed == null ? "待核对" :
            installed == catalog.Version ? "版本一致" : installed > catalog.Version ? "调试器版本较新" : "有新固件";
        var header = V(10, Between(H(8, I("\uE950", 19, Blue), T("设备维护", 18, true), Badge("LY-Link")),
            Maintaining ? Btn("取消", () => maintenanceStop?.Cancel(), "", "red") :
            Allow(Btn("检查官网固件", FetchCatalog, "\uE72C", "blue"), MaintenanceIdle)),
            Cols((1.2, V(4, Small("当前设备"), T(session?.Product ?? (device == null ? "等待接入" : "待连接"), 15, true))),
                (1, V(4, Small("已安装固件"), Mono(firmware ?? "—", 16))),
                (1, V(4, Small("官网版本"), Mono(catalog == null ? "—" : $"v{catalog.Version}", 16, Blue))),
                (-1, Badge(status, status == "版本一致" ? Green : Blue, Bg, true))),
            Wrap($"序列号  {device?.Serial ?? "—"}    ·    端口  {device?.Port ?? "未识别"}    ·    {(online ? "USB 已连接" : "未连接")}", 13));
        if (Maintaining) header.Children.Add(new ProgressBar { IsIndeterminate = true });
        if (maintenanceNote != "") header.Children.Add(Wrap(maintenanceNote, 13, Blue));

        var steps = new[] { "保存记录", "核对固件", "官网升级", "重新连接", "比较结果" };
        int step = beforeUpgrade == null ? 0 : afterUpgrade != null ? 4 : NewProbeSession ? 4 : catalog == null ? 1 : session == null ? 3 : 2;
        header.Children.Add(Rule());
        header.Children.Add(Cols(steps.Select((s,i) => (1d, (FrameworkElement)T($"{i + 1}  {s}", 13, i == step, i == step ? Blue : Muted))).ToArray()));
        header.Children.Add(Wrap("步骤仅作提示。实际写入由官网完成，本页不会自动刷写。", 12));
        var upgrade = V(11, Between(T("固件与升级", 16, true), Badge(catalog?.Date ?? "按需联网", Muted, Bg)));
        if (catalog == null)
            upgrade.Children.Add(Box(Wrap("点击「检查官网固件」获取更新说明和 SHA-256。联网只请求官网目录或镜像，不上传设备信息。", 14, Ink), Soft, 14));
        else
        {
            var notes = V(6);
            foreach (var note in catalog.Notes) notes.Children.Add(Wrap("•  " + note.Replace("\u63a2\u9488", "调试器"), 13, Ink));
            upgrade.Children.Add(new ScrollViewer { MaxHeight = 156, Content = notes });
            var hash = Wrap("SHA-256    " + catalog.Sha256, 12); hash.IsTextSelectionEnabled = true;
            upgrade.Children.Add(Box(hash, Bg, 10));
            upgrade.Children.Add(Left(H(8, Allow(Btn("下载并校验", () => CheckProbeFile(true), "\uE896"), MaintenanceIdle),
                Allow(Btn("校验本地 BIN", () => CheckProbeFile(false), "\uE8E5"), MaintenanceIdle))));
            if (imageCheck.Length > 0) upgrade.Children.Add(Wrap(imageCheck, 13, Green));
        }
        upgrade.Children.Add(Rule());
        upgrade.Children.Add(Wrap("按序列号记录任务，退出其他串口和调试工具。浏览器中进入「设备升级」或「设置与升级」，核对版本后再授权刷写。"));
        upgrade.Children.Add(Left(Allow(Btn("打开官方升级工具", () => OfficialUpgrade(false), "\uE8A7", "blue"), ProbeIdle)));
        if (!ProbeIdle && !Maintaining) upgrade.Children.Add(Wrap("请先停止追踪、数据监听、示波器及其他调试器操作。", 13, Gold));

        var record = V(11, Between(T("任务与生产计数", 16, true), Allow(Link("导出记录", SaveMaintenance), beforeUpgrade != null && MaintenanceIdle)),
            Left(H(5, Allow(Link("打开记录", OpenMaintenance), MaintenanceIdle), Allow(Btn("记录升级前", () => CaptureMaintenance(false), "\uE74E"), ProbeIdle && online),
                Allow(Btn("核对升级后", () => CaptureMaintenance(true), "\uE73E"), ProbeIdle && NewProbeSession))));
        if (beforeUpgrade is not { } previous)
            record.Children.Add(Box(V(8, T("升级前", 14, true, Blue), Wrap("用 USB 直连调试器，断开无线链路并读取任务。记录只含设备报告的字段，仍需单独备份工程。"),
                T("重启后", 14, true, Blue), Wrap("关闭网页连接，刷新设备列表，重新连接原序列号，比较版本和计数。未返回的字段按未知处理。")), Soft, 14));
        else
        {
            record.Children.Add(Wrap($"{previous.Serial}    ·    {previous.CapturedAt:HH:mm:ss}    ·    {previous.Firmware} → {afterUpgrade?.Firmware ?? "待复核"}", 13, Ink));
            if (!NewProbeSession)
                record.Children.Add(Wrap("上方为历史快照。请在升级完成后重新连接同一序列号，再核对设备。", 13, Gold));
            var rows = V(6, Cols((1, Small("字段")), (1, Small("升级前")), (1, Small("升级后"))), Rule());
            var keys = previous.Fields.Keys.Union(afterUpgrade?.Fields.Keys ?? Array.Empty<string>());
            foreach (string key in keys)
            {
                var a = previous.Fields.GetValueOrDefault(key);
                var b = afterUpgrade?.Fields.GetValueOrDefault(key);
                rows.Children.Add(Cols((1, Wrap(key, 12)), (1, Wrap(a ?? "未知", 12, Ink)),
                    (1, Wrap(afterUpgrade == null ? "—" : b ?? "未知", 12, a != b && afterUpgrade != null ? Gold : Ink))));
            }
            record.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 250 });
            record.Children.Add(Wrap("关闭前请导出，之后可重新打开。记录包含设备标识与生产信息，分享前请核对。", 12));
        }
        var recovery = V(8, Between(T("电脑找不到 LY-Link", 15, true), Link("官方恢复指南", async () =>
            await Launcher.LaunchUriAsync(new Uri("https://wiki.lyiot.cn/ly-link/10-固件在线升级与救砖.html")))),
            Wrap("先断开目标板，使用支持数据的 Type-C 线。按住 BOOT，短按 RESET，再松开 BOOT。进入官方工具选择 ESP32-S3 串口，恢复过程中保持连接。", 13),
            Left(Allow(Btn("进入官方 ROM 恢复", () => OfficialUpgrade(true)), ProbeIdle)));
        return V(12, Panel(header), narrow ? V(12, Panel(upgrade), Panel(record)) :
            Cols((1, Panel(upgrade)), (1, Anchor(Panel(record), 12))), Panel(recovery));
    }
}
