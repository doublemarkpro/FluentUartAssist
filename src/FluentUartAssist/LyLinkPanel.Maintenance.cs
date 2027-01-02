using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;
using System.Text.Json;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    internal Func<string, bool>? IsPortInUse { get; set; }
    LyLinkFirmware? catalog;
    LyLinkMaintenanceSnapshot? beforeUpgrade, afterUpgrade;
    WeakReference<Connection>? baselineConnection;
    bool NewProbeSession => beforeUpgrade != null && session != null &&
        string.Equals(session.Hid.Serial, beforeUpgrade.Serial, StringComparison.OrdinalIgnoreCase) &&
        !(baselineConnection?.TryGetTarget(out var old) == true && old == session);
    CancellationTokenSource? maintenanceStop;
    string maintenanceNote = "", imageCheck = "";
    bool Maintaining => maintenanceStop != null;
    bool MaintenanceIdle => page == 24 && !busy && !modal && !disposed && !Maintaining;
    bool ProbeIdle => !Tracing && !listening && !FlashRunning && !scopeRunning && MaintenanceIdle;

    async Task Maintain(string title, Func<CancellationToken, Task> run)
    {
        if (!MaintenanceIdle) return;
        using var stop = new CancellationTokenSource();
        maintenanceStop = stop; maintenanceNote = title; error = "";
        try
        {
            Render();
            await run(stop.Token);
            if (!disposed && maintenanceNote != title) Log("设备维护", maintenanceNote);
        }
        catch (OperationCanceledException) { maintenanceNote = stop.IsCancellationRequested ? "已取消。" : "操作超时，请检查网络后重试。"; }
        catch (Exception e) { maintenanceNote = title + "未完成"; error = e.Message; Log("设备维护", error); }
        finally { maintenanceStop = null; Render(); }
    }

    async void FetchCatalog()
    {
        await Maintain("检查官网固件", async token =>
        {
            catalog = null; imageCheck = "";
            var release = await LyLinkFirmware.Latest(token);
            token.ThrowIfCancellationRequested();
            catalog = release;
            maintenanceNote = $"已获取官网目录 · {DateTime.Now:HH:mm:ss}";
        });
    }

    async void CheckProbeFile(bool download)
    {
        if (catalog is not { } release || !MaintenanceIdle || XamlRoot == null) return;
        await Maintain(download ? "下载并核对镜像" : "检查本地镜像", async token =>
        {
            imageCheck = "";
            var window = XamlRoot.ContentIslandEnvironment.AppWindowId;
            byte[] bytes;
            if (download)
            {
                bytes = await release.VerifiedImage(token);
                token.ThrowIfCancellationRequested();
                if (disposed) return;
                if (page != 24 || modal || XamlRoot == null || XamlRoot.ContentIslandEnvironment.AppWindowId != window)
                {
                    maintenanceNote = "镜像校验通过。窗口已切换或有其他对话框，未保存文件。";
                    return;
                }
                var save = new FileSavePicker(window) { SuggestedFileName = $"LY-Link-v{release.Version}", DefaultFileExtension = ".bin" };
                save.FileTypeChoices.Add("调试器镜像", [".bin"]);
                modal = true;
                string? path;
                try { path = (await save.PickSaveFileAsync())?.Path; }
                finally { modal = false; }
                if (path == null) { maintenanceNote = "下载校验通过，已取消保存。"; return; }
                if (!path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ||
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                    throw new IOException("请在本地硬盘选择新的 BIN 文件。");
                token.ThrowIfCancellationRequested();
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await file.WriteAsync(bytes);
                release.Validate(await Task.Run(() => FirmwareFile.ReadLimited(path, LyLinkFirmware.MaxSize)));
            }
            else
            {
                var open = new FileOpenPicker(window);
                open.FileTypeFilter.Add(".bin");
                modal = true;
                string? path;
                try { path = (await open.PickSingleFileAsync())?.Path; }
                finally { modal = false; }
                if (path == null) { maintenanceNote = "已取消文件检查。"; return; }
                bytes = await Task.Run(() => FirmwareFile.ReadLimited(path, LyLinkFirmware.MaxSize), token);
                release.Validate(bytes);
            }
            imageCheck = $"{(download ? "已另存" : "本地文件")} · {bytes.Length:N0} B · ESP32-S3 · SHA-256 与目录一致";
            maintenanceNote = $"已完成 v{release.Version} 镜像检查。";
        });
    }

    async void CaptureMaintenance(bool after)
    {
        if (!ProbeIdle || session is not { } c || after && !NewProbeSession) return;
        if (!after && beforeUpgrade != null && !await Dialog("替换维护记录", Wrap("新快照将替换当前升级前后的记录，如需保留请先导出。"), "重新记录")) return;
        if (!ProbeIdle || session != c) return;
        await Maintain("读取设备与任务", async token =>
        {
            busy = true;
            try
            {
                await polling;
                if (session != c || disposed) throw new IOException("连接已变化，请重新核对。");
                var snapshot = await Task.Run(() => c.Client.ReadLocalOffline(c.Hid.Serial), token);
                token.ThrowIfCancellationRequested();
                if (session != c || disposed) return;
                if (after)
                {
                    if (beforeUpgrade == null) throw new InvalidOperationException("缺少升级前快照。");
                    var changes = beforeUpgrade.Compare(snapshot);
                    afterUpgrade = snapshot;
                    maintenanceNote = $"已核对同一序列号，设备报告的任务字段变化 {changes.Count} 项。";
                }
                else
                {
                    beforeUpgrade = snapshot; afterUpgrade = null; baselineConnection = new(c);
                    maintenanceNote = $"已记录 {snapshot.Fields.Count} 项，升级后请重新连接同一调试器。";
                }
            }
            finally { busy = false; }
        });
    }

    async void SaveMaintenance()
    {
        if (beforeUpgrade == null || XamlRoot == null || !MaintenanceIdle) return;
        modal = true;
        try
        {
            var save = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"LY-Link-maintenance-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".json" };
            save.FileTypeChoices.Add("维护记录", [".json"]);
            if (await save.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 JSON 文件。");
            var report = new { Before = beforeUpgrade, After = afterUpgrade, Catalog = catalog,
                Changes = afterUpgrade == null ? null : beforeUpgrade.Compare(afterUpgrade) };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            maintenanceNote = $"已导出记录 · {Path.GetFileName(path)}";
        }
        catch (Exception e) { Warn(e.Message); }
        finally { modal = false; Render(); }
    }

    async void OfficialUpgrade(bool recovery)
    {
        if (!ProbeIdle) return;
        var c = session;
        var selectedDevice = c?.Device ?? devices.ElementAtOrDefault(selected);
        bool PortBusy() => selectedDevice?.Port is string port && IsPortInUse?.Invoke(port) == true;
        bool Claimed() => selectedDevice?.Serial is { Length: > 0 } serial && IsClaimed?.Invoke(serial) == true;
        if (Claimed()) { Warn("此调试器在另一个窗口使用中，请先断开该连接。"); return; }
        if (PortBusy()) { Warn($"请先关闭占用 {selectedDevice!.Port} 的串口会话。"); return; }
        string title = recovery ? "打开 ROM 恢复工具" : "转到官方设备升级";
        var body = V(11, Wrap(selectedDevice == null ? "当前未选择调试器，请在官网仔细核对设备。" :
            $"{selectedDevice.Serial}   ·   {selectedDevice.Port ?? "端口未知"}   ·   {c?.Version ?? "未连接"}", 14, Ink),
            Wrap("将打开 link.lyiot.cn 官方工作台。请在浏览器选择「设备升级」或「设置与升级」，核对固件与硬件版本后，手动授权正确的 ESP32-S3 串口。"),
            Wrap("请先断开目标板和其他调试器，保存离线工程与生产计数，关闭占用该串口的程序。刷写过程中保持供电，不要拔线。", 13, Gold));
        if (c != null) body.Children.Add(Wrap("继续会释放本窗口的 Control HID，保持调试器当前供电状态。"));
        if (c != null && beforeUpgrade?.Serial != c.Hid.Serial) body.Children.Add(Wrap("没有这台调试器的升级前快照，之后无法自动对照计数。", 13, Gold));
        if (!await Dialog(title, Sized(body, 410), "打开官方工具") || !ProbeIdle || c != session) return;
        await Maintain(title, async token =>
        {
            busy = true;
            try
            {
                await polling;
                if (disposed || c != session) throw new IOException("调试器连接已变化，请重新核对。");
                token.ThrowIfCancellationRequested();
                if (c == null && selectedDevice != null)
                {
                    var current = await Task.Run(LyLinkHid.Scan, token);
                    token.ThrowIfCancellationRequested();
                    if (!current.Contains(selectedDevice))
                        throw new IOException("未找到原先选择的设备，请刷新后重新核对。");
                }
                if (disposed || Claimed() || PortBusy() || (session?.Device ?? devices.ElementAtOrDefault(selected)) != selectedDevice)
                    throw new IOException("设备或串口状态变化，请重新核对。");
                if (c != null) End("已释放调试器，请在官方工具中继续。");
                if (!await Launcher.LaunchUriAsync(new Uri("https://link.lyiot.cn/flash")))
                    throw new IOException("无法启动浏览器。请手动打开 https://link.lyiot.cn/flash。");
                maintenanceNote = "已打开官网。请等待调试器重启后刷新列表，重新连接并核对版本、任务和计数。";
            }
            finally { busy = false; }
        });
    }
}
