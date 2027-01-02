using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private sealed record OfflineRecord(DateTimeOffset At, string Serial, string Operation, string TaskName,
        string? Target, string? PackageSha256, string Result, LyLinkMaintenanceSnapshot Before,
        LyLinkMaintenanceSnapshot? After, LyLinkOfflineProgress? Progress);

    private OfflineRecord[] recordedBatch = [];
    private string recordedName = "";
    private readonly List<OfflineRecord> offlineRecords = [];
    private LyLinkOfflinePackage? offlinePackage;
    private LyLinkMaintenanceSnapshot? offlineSnapshot, offlinePrevious;
    private LyLinkOfflineProgress? offlineProgress;
    private string offlineMessage = "";
    private bool offlineWarning;
    private bool OfflineDeviceBusy { get; set; }
    private bool OfflineIdle => page == 10 && !disposed && !busy && !modal && !OfflineDeviceBusy;
    private bool OfflineReady => OfflineIdle && online && !Tracing && !listening && !FlashRunning;

    private void ResetOfflineDevice()
    {
        offlinePrevious = offlineSnapshot = null;
        offlineProgress = null;
        offlineMessage = "";
        offlineWarning = false;
    }

    private async void SelectOfflinePackage()
    {
        if (!OfflineIdle || XamlRoot == null) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".lylink");
            if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
            offlinePackage = null;
            offlinePackage = await Task.Run(() => LyLinkOfflinePackage.Load(path));
            error = "";
        }
        catch (Exception ex) { error = "未载入工程 · " + ex.Message; }
        finally { modal = false; if (!disposed) Render(); }
    }

    private async void RefreshOffline()
    {
        if (!OfflineReady || session is not { } c) return;
        busy = OfflineDeviceBusy = true;
        hint = "正在查询本地 LY-Link任务与生产计数…";
        error = offlineMessage = "";
        offlineWarning = false;
        offlineProgress = null;
        Render();
        try
        {
            await polling;
            if (disposed || c != session) return;
            var current = await Task.Run(() => c.Client.ReadLocalOffline(c.Hid.Serial));
            offlinePrevious = offlineSnapshot;
            offlineSnapshot = current;
            try { offlineProgress = await Task.Run(c.Client.ReadOfflineProgress); }
            catch (Exception ex)
            {
                offlineWarning = true;
                offlineMessage = "已读取任务，执行状态未知 · " + ex.Message;
            }
        }
        catch (Exception ex)
        {
            ResetOfflineDevice();
            error = "未能查询本地任务 · " + ex.Message;
        }
        finally
        {
            busy = OfflineDeviceBusy = false;
            hint = "";
            if (!disposed) Render();
        }
    }

    private void OfflineStage(string stage)
    {
        hint = stage;
        if (!disposed) Render();
    }

    private async Task<LyLinkOfflineOutcome> ObserveOffline(LyLinkOfflineDevice operation)
    {
        var run = new LyLinkOfflineRun(operation.Progress);
        var time = Stopwatch.StartNew();
        while (!disposed && time.Elapsed < TimeSpan.FromSeconds(60))
        {
            await Task.Delay(200);
            if (disposed) break;
            var progress = await Task.Run(operation.Poll);
            offlineProgress = progress;
            if (page == 10 && visible) foreach (var update in refresh) update();
            var result = run.Observe(progress);
            if (result != LyLinkOfflineOutcome.Waiting) return result;
        }
        return LyLinkOfflineOutcome.Unknown;
    }

    private async void StartOfflineOperation(bool execute)
    {
        if (!OfflineReady || session is not { } c || offlineSnapshot is not { } shown ||
            offlineProgress is not { Idle: true } || XamlRoot == null) return;
        var package = execute ? null : offlinePackage;
        if (!execute && package == null) return;
        if (!MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用烧录工具。"); return; }
        string action = execute ? "执行" : "部署";
        string name = "";
        var serial = c.Hid.Serial;
        LyLinkOfflineDevice? op = null;
        LyLinkMaintenanceSnapshot? after = null;
        busy = OfflineDeviceBusy = true;
        error = offlineMessage = "";
        offlineWarning = true;
        try
        {
            OfflineStage(execute ? "正在通过 SWD 核对本地目标…" : "正在核对调试器、磁盘和任务…");
            await polling;
            if (disposed || session != c || page != 10) return;
            op = await Task.Run(() => LyLinkOfflineDevice.Prepare(c.Client, serial, execute, c.HasMeter));
            if (shown.Compare(op.Snapshot).Count != 0 || shown.Firmware != op.Snapshot.Firmware ||
                shown.Product != op.Snapshot.Product)
            {
                offlinePrevious = shown;
                offlineSnapshot = op.Snapshot;
                offlineProgress = op.Progress;
                offlineMessage = "任务或计数已变化，已刷新快照。请重新核对。";
                return;
            }
            var volume = execute ? null : await Task.Run(() => LyLinkOfflineVolume.Find(serial));
            name = package?.Job.Name ?? LyLinkOfflineDevice.TaskName(op.Snapshot)
                ?? throw new InvalidOperationException("无法从设备回读确认唯一任务名。");
            if (disposed || session != c || page != 10 || modal ||
                !await ConfirmOffline(op, volume, package, name) || disposed || session != c || page != 10) return;
            offlinePrevious = op.Snapshot;
            offlineSnapshot = null;
            offlineProgress = null;
            if (execute)
            {
                OfflineStage("正在提交已缓存任务，请保持供电…");
                bool queued = await Task.Run(() => op.Execute(name));
                if (!queued) offlineMessage = "调试器未接受排队请求，请核对任务和剩余次数。";
                else
                {
                    OfflineStage("调试器已接受排队请求，正在等候本次执行结果…");
                    var result = await ObserveOffline(op);
                    offlineWarning = result != LyLinkOfflineOutcome.Completed;
                    offlineMessage = result switch
                    {
                        LyLinkOfflineOutcome.Completed => "调试器报告烧录完成。应用启动情况需另行确认。",
                        LyLinkOfflineOutcome.Failed => "调试器报告烧录失败。此次可能消耗计数和序列号。",
                        _ => "执行结果未知，设备可能仍在运行。请查看屏幕并重新查询，切勿重复提交。"
                    };
                    if (result == LyLinkOfflineOutcome.Unknown) return;
                }
                after = await Task.Run(() => c.Client.ReadLocalOffline(serial));
                if (LyLinkOfflineDevice.TaskName(after) != name || after.Firmware != op.Snapshot.Firmware)
                {
                    offlineWarning = true;
                    offlineMessage = "任务名或固件版本发生变化，无法将执行结果和计数归属于本次任务。请先核对调试器。";
                }
            }
            else
            {
                OfflineStage("正在传输原包并等候调试器回读，请勿拔出…");
                await Task.Run(() => op.Deploy(volume!, package!));
                var wait = Stopwatch.StartNew();
                while (!disposed && wait.Elapsed < TimeSpan.FromSeconds(10))
                {
                    await Task.Delay(500);
                    if (disposed) return;
                    after = await Task.Run(() => c.Client.ReadLocalOffline(serial));
                    if (LyLinkOfflineDevice.TaskName(after) == name) break;
                }
                offlineMessage = LyLinkOfflineDevice.TaskName(op.Snapshot) == name
                    ? "原包已传输。旧任务同名，无法仅凭名称确认已更新。请核对调试器屏幕与工程版本。"
                    : after != null && LyLinkOfflineDevice.TaskName(after) == name
                    ? "原包已传输并回读到新任务名。包内容仍需核对，未执行烧录。"
                    : "原包已传输，未确认调试器接受新任务。请查看屏幕并重新查询。";
            }
        }
        catch (Exception ex)
        {
            offlineWarning = true;
            if (op?.Attempted == true)
                offlineMessage = (offlineMessage.Length == 0 ? $"{action}结果未知" : offlineMessage + " 计数未回读") +
                    " · " + ex.Message + " 请查看调试器并重新查询，未自动重试。";
            else
            {
                offlineSnapshot = null;
                offlineProgress = null;
                offlineMessage = $"未提交{action} · {ex.Message}";
            }
        }
        finally
        {
            MainWindow.FlashLease.Release();
            if (op?.Attempted == true)
            {
                if (execute) InvalidateDebug("离线任务已提交，请重新识别目标。");
                offlineSnapshot = after;
                var record = new OfflineRecord(DateTimeOffset.Now, serial, action, name, op.Target?.Model,
                    package?.Digest, offlineMessage, op.Snapshot, after, offlineProgress);
                offlineRecords.Insert(0, record);
                if (offlineRecords.Count > 100) offlineRecords.RemoveAt(100);
                Log("离线", $"{serial} · {action} {name} · {offlineMessage}");
                // Refresh explicitly before authorizing a subsequent operation.
                offlineProgress = null;
            }
            hint = "";
            busy = OfflineDeviceBusy = false;
            nextMeter = nextRadio = 0;
            if (!disposed) Render();
        }
    }

    private async void LoadOfflineBatch()
    {
        if (!OfflineIdle || XamlRoot == null) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".json");
            if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
            var batch = await Task.Run(() => JsonSerializer.Deserialize<OfflineRecord[]>(FirmwareFile.ReadLimited(path, 4 << 20)));
            if (batch == null || batch.Length is < 1 or > 100 || batch.Any(x =>
                x?.Before == null || string.IsNullOrWhiteSpace(x.Serial) || x.Serial != x.Before.Serial ||
                x.Result == null || x.TaskName == null || x.Operation == null ||
                x.Progress != null && x.Progress.Message == null || !SnapshotValid(x.Before) ||
                x.After != null && (x.After.Serial != x.Serial || !SnapshotValid(x.After))))
                throw new InvalidDataException("记录缺失或设备编号不一致。");
            recordedBatch = batch; recordedName = Path.GetFileName(path); error = "";
        }
        catch (Exception ex) { Warn("无法打开存档。" + ex.Message); }
        finally { modal = false; if (!disposed) Render(); }

        static bool SnapshotValid(LyLinkMaintenanceSnapshot s) => s.Fields.Count is > 0 and <= 128 && s.Fields.All(p => p.Value != null);
    }

    private async void CsvOfflineRecords()
    {
        if (!OfflineIdle || XamlRoot == null || offlineRecords.Count == 0) return;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                { SuggestedFileName = $"LY-Link-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".csv" };
            picker.FileTypeChoices.Add("生产计数", [".csv"]);
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择新 CSV 文件。");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(true));
            await writer.WriteLineAsync("提交时间,设备,操作,工程,目标,工程 SHA-256,结果,原始字段,提交前,提交后");
            foreach (var x in offlineRecords)
                foreach (string key in x.Before.Fields.Keys.Union(x.After?.Fields.Keys ?? []))
                    await writer.WriteLineAsync(string.Join(",", new[] { x.At.ToString("O"), x.Serial, x.Operation, x.TaskName, x.Target,
                        x.PackageSha256, x.Result, key, x.Before.Fields.GetValueOrDefault(key), x.After?.Fields.GetValueOrDefault(key) }
                        .Select(LyLinkBatchSummary.Cell)));
            Log("离线", $"已导出 {offlineRecords.Count} 次操作及原始字段。");
        }
        catch (Exception ex) { Warn("导出 CSV 失败。" + ex.Message); }
        finally { modal = false; if (!disposed) Render(); }
    }

    private async void ExportOfflineRecords()
    {
        if (!OfflineIdle || XamlRoot == null || offlineRecords.Count == 0) return;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"LY-Link-offline-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".json" };
            picker.FileTypeChoices.Add("离线任务记录", new[] { ".json" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 .json 文件。");
            var json = JsonSerializer.Serialize(offlineRecords, new JsonSerializerOptions
            { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });
            await File.WriteAllTextAsync(path, json);
            Log("离线", $"已导出 {offlineRecords.Count} 条离线记录。");
        }
        catch (Exception ex) { if (!disposed) Warn("导出失败 · " + ex.Message); }
        finally { modal = false; if (!disposed) Render(); }
    }
}
