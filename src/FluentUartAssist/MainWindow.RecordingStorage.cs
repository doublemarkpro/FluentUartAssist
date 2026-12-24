using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static FluentUartAssist.Core.RecordingPlan;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _storageScan;
    private readonly DispatcherTimer _diskTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private int _estimateId;
    private bool _cleaning, _diskPending;
    private DslSizeReference? _lastDslSize;
    private DslSizeReference? _currentDslEstimate;

    private void CleanStreamChanged(object sender, RoutedEventArgs args) => SavePreferences();

    private void InitializeStorage(string path)
    {
        SampleFolder.Text = string.IsNullOrEmpty(path) ? Path.Combine(Path.GetDirectoryName(_settingsPath)!, "Captures") : path;
        ToolTipService.SetToolTip(SampleFolder, SampleFolder.Text);
        _diskTimer.Tick += (_, _) => RefreshCapacity();
        SettingsLayout.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (SettingsLayout.Visibility == Visibility.Visible && !_closed)
            {
                ReloadStorage();
                _diskTimer.Start();
            }
            else
            {
                _diskTimer.Stop();
                _storageScan?.Cancel();
            }
        });
    }

    private async void UpdateRecordingEstimate(int count)
    {
        int request = ++_estimateId;
        var folder = SampleFolder.Text;
        bool timed = _timing.Streaming && count > 0;
        StorageEstimate.Visibility = ShowFlash(timed);
        CleanStreamCache.Visibility = ShowFlash(_timing.Streaming);
        PlannedCache.Text = PlannedDsl.Text = "—";
        PlannedDslLabel.Text = "预计 DSL";
        PlannedCacheLabel.Text = "预计分段缓存";
        try
        {
            var plan = new RecordingPlan(_timing.Rate, count, timed ? _timing.TargetSamples(CustomSeconds) : 0);
            if (timed)
            {
                if (_timing.StreamSeconds > 0) PlannedCacheLabel.Text = $"预计缓存 · {Duration(_timing.StreamSeconds)}";
                PlannedCache.Text = plan.Samples == 0 ? "不限时" : Size(plan.EstimatedBytes);
                int mask = EnabledPins().Sum(pin => 1 << pin.Id);
                long? current = _currentDslEstimate?.Predict(plan, mask);
                long? estimate = current ?? _lastDslSize?.Predict(plan, mask);
                if (_timing.StreamSeconds > 0) PlannedDslLabel.Text = $"预计 DSL · {Duration(_timing.StreamSeconds)}";
                ToolTipService.SetToolTip(PlannedDsl, current.HasValue ? "按本次波形抽样压缩结果，换算到计划总时长。" :
                    estimate.HasValue ? "按上次相同采样率和通道的全程 DSL，换算到计划总时长。" : "压缩大小取决于实际波形。");
                PlannedDsl.Text = plan.Samples == 0 ? "按实录时长" : !LogicDsl.CanExport(plan.Samples, count) ? "需分段导出" :
                    estimate is long bytes ? "≈ " + Size(bytes) : "停止后估算";
            }
            var disk = await Task.Run(() => RecordingDisk.Read(folder));
            if (request != _estimateId || _closed) return;
            var space = $"可用 {Size(disk.Free)}";
            if (timed)
            {
                if (_timing.StreamSeconds == Custom) space = $"{LiveDuration(plan.Samples / (double)plan.Rate)} · {space}";
                space += $"\n按剩余空间约可录 {LiveDuration(plan.AvailableSeconds(disk.Free))}";
                try { plan.CheckSpace(disk.Free, true); }
                catch (Exception ex) { space = ex.Message; }
            }
            SampleSpace.Text = space;
        }
        catch (Exception ex) { if (!_closed && request == _estimateId) SampleSpace.Text = ex.Message; }
    }

    private async void RefreshCapacity()
    {
        if (_diskPending || _closed) return;
        _diskPending = true;
        string folder = SampleFolder.Text;
        try
        {
            var disk = await Task.Run(() => RecordingDisk.Read(folder));
            if (folder != SampleFolder.Text || _closed) return;
            StorageCapacity.Text = $"磁盘可用 {Size(disk.Free)}   /   总容量 {Size(disk.Total)}";
            StorageUsage.Value = disk.Total == 0 ? 0 : Math.Clamp(100d * (disk.Total - disk.Free) / disk.Total, 0, 100);
        }
        catch (Exception ex) { if (!_closed) { StorageCapacity.Text = ex.Message; StorageUsage.Value = 0; } }
        finally { _diskPending = false; }
    }

    private bool ProtectedRecording(LogicRecording entry) => _windows.Members.Any(w =>
        entry.Contains(w._logicPath) || entry.Contains(w._series?.Path) ||
        entry.Contains(w._liveSession?.Journal));

    private void RefreshStorage(object sender, RoutedEventArgs args) => ReloadStorage();

    private async void ReloadStorage()
    {
        if (_closed || _cleaning || SettingsLayout.Visibility != Visibility.Visible) return;
        StorageChoose.IsEnabled = _sampleStop == null;
        StorageLocation.Text = SampleFolder.Text;
        string folder = SampleFolder.Text;
        RefreshCapacity();
        _storageScan?.Cancel();
        using var scan = _storageScan = new CancellationTokenSource();
        StorageRecords.ItemsSource = null;
        StorageDetails.Text = "正在统计采集记录…";
        try
        {
            var entries = await Task.Run(() => LogicRecording.Scan(folder, scan.Token), scan.Token);
            if (_closed || scan.IsCancellationRequested || _cleaning) return;
            var idle = entries.Where(e => !ProtectedRecording(e)).ToArray();
            StorageDetails.Text = $"已完成 {entries.Length} 组 · 占用 {Size(entries.Sum(e => e.Bytes))} · 可清理 {Size(idle.Sum(e => e.Bytes))}" +
                (entries.Length == idle.Length ? "" : $" · 使用中 {entries.Length - idle.Length} 组");
            StorageRecords.ItemsSource = idle;
            StorageRecords.Visibility = ShowFlash(idle.Length > 0);
            UpdateStorageSelection();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && !scan.IsCancellationRequested) StorageDetails.Text = ex.Message; }
        finally { if (_storageScan == scan) _storageScan = null; }
    }

    private void SelectStorage(object sender, RoutedEventArgs args)
    {
        if (StorageRecords.SelectedItems.Count == StorageRecords.Items.Count) StorageRecords.SelectedItems.Clear();
        else StorageRecords.SelectAll();
    }

    private LogicRecording[] SelectedRecords() => StorageRecords.SelectedItems.OfType<LogicRecording>().ToArray();

    private void StorageSelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateStorageSelection();

    private void UpdateStorageSelection()
    {
        var items = SelectedRecords();
        StorageSelected.Text = items.Length == 0 ? "" : $"已选 {items.Length} 组 · {Size(items.Sum(i => i.Bytes))}";
        ReviewStorage.IsEnabled = !_cleaning && !AnalysisBusy && items is [{ Wave: not null }];
        DeleteStorage.IsEnabled = !_cleaning && items.Length > 0;
    }

    private async void ReviewRecording(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || _cleaning || SelectedRecords() is not [{ Wave: string file }]) return;
        OpenLogic(this, new());
        await OpenLogicFile(file);
    }

    private async void CleanRecordings(object sender, RoutedEventArgs args)
    {
        var items = SelectedRecords();
        if (_cleaning || items.Length == 0) return;
        _cleaning = true;
        UpdateStorageSelection();
        try
        {
            string names = string.Join("\n", items.Take(5).Select(i => i.ToString()));
            if (items.Length > 5) names += $"\n另有 {items.Length - 5} 组";
            var dialog = Dialog($"永久删除 {items.Length} 组采集记录？",
                $"{SampleFolder.Text}\n\n{names}\n\n预计释放 {Size(items.Sum(i => i.Bytes))}。删除后无法撤销，引用这些波形的工程将无法重新加载。",
                "永久删除", SettingsLayout);
            dialog.DefaultButton = ContentDialogButton.Close;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
            int removed = 0;
            string? problem = null;
            foreach (var entry in items)
            {
                if (_closed) return;
                if (ProtectedRecording(entry)) { problem = "部分记录正在使用。"; continue; }
                try { await Task.Run(entry.Delete); removed++; }
                catch (Exception ex) { problem = ex.Message; }
            }
            if (!_closed) Notify($"已清理 {removed} 组。" + problem, problem == null ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (Exception ex) { if (!_closed) Notify(ex.Message); }
        finally
        {
            _cleaning = false;
            ReloadStorage();
            if (!_closed) UpdateSampleMode();
        }
    }
}
