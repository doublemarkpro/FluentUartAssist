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
    private CaptureEntry[] _stored = [], _filtered = [];
    private string _storageLogic = "", _storagePower = "";
    private static readonly long[] StorageMinimum = [0, 10L << 20, 100L << 20, 1L << 30];
    private static readonly int[] StorageDays = [0, 7, 30, 90];
    private DslSizeReference? _lastDslSize;
    private DslSizeReference? _currentDslEstimate;

    private void CleanStreamChanged(object sender, RoutedEventArgs args) => SavePreferences();

    private void InitializeStorage(string path, CaptureRetention retention)
    {
        _retention = retention;
        StorageKind.ItemsSource = new[] { "全部记录", "逻辑分析仪", "电源 DLOG", "异常中断" };
        StorageAge.ItemsSource = new[] { "全部时间", "7 天前", "30 天前", "90 天前" };
        StorageSize.ItemsSource = new[] { "不限大小", "≥ 10 MiB", "≥ 100 MiB", "≥ 1 GiB" };
        StorageSort.ItemsSource = new[] { "最近写入", "最早写入", "最大优先", "最小优先" };
        foreach (var combo in new[] { StorageKind, StorageAge, StorageSize, StorageSort })
        {
            combo.SelectedIndex = 0;
            combo.SelectionChanged += (_, _) => FilterStorage();
        }
        StorageScope.SelectionChanged += (_, _) => ReloadStorage();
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
        string folder = _storageLogic;
        try
        {
            var disk = await Task.Run(() => RecordingDisk.Read(folder));
            if (folder != _storageLogic || _closed) return;
            StorageCapacity.Text = $"逻辑目录所在磁盘可用 {Size(disk.Free)}   /   总容量 {Size(disk.Total)}";
            StorageUsage.Value = disk.Total == 0 ? 0 : Math.Clamp(100d * (disk.Total - disk.Free) / disk.Total, 0, 100);
        }
        catch (Exception ex) { if (!_closed) { StorageCapacity.Text = ex.Message; StorageUsage.Value = 0; } }
        finally { _diskPending = false; }
    }

    private bool ProtectedRecording(CaptureEntry entry) => _windows.Members.Any(w =>
        entry.Contains(w._logicPath) || entry.Contains(w._series?.Path) ||
        entry.Contains(w._liveSession?.Journal) || entry.Contains(w._powerPath) || entry.Contains(w._nRecord?.Path));

    private string PowerFolder => _powerReady ? NFolder.Text : NRecordFolder(ReadNOptions());

    private async void BrowseStorage(object sender, RoutedEventArgs args)
    {
        try
        {
            var folder = SelectedRecords() is [var entry] ? Path.GetDirectoryName(entry.PathName)! :
                StorageKind.SelectedIndex == (int)CaptureFilter.Power ? _storagePower : _storageLogic;
            if (string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            await Windows.System.Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(folder));
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private void RefreshStorage(object sender, RoutedEventArgs args) => ReloadStorage();

    private async void ReloadStorage()
    {
        if (_closed || _cleaning || SettingsLayout.Visibility != Visibility.Visible) return;
        bool defaults = StorageScope.SelectedIndex == 1;
        StorageChoose.IsEnabled = !defaults && _sampleStop == null;
        UpdateRetentionSummary();
        _storageScan?.Cancel();
        using var scan = _storageScan = new CancellationTokenSource();
        _stored = _filtered = [];
        StorageRecords.ItemsSource = null;
        StorageTable.Visibility = Visibility.Collapsed;
        UpdateStorageSelection();
        StorageDetails.Text = "正在统计采集记录…";
        try
        {
            string logic = _storageLogic = defaults ? LocalFiles.PathFor("Captures") : SampleFolder.Text;
            string power = _storagePower = defaults ? NRecordFolder(null) : PowerFolder;
            StorageLocation.Text = logic;
            StoragePower.Text = power;
            ToolTipService.SetToolTip(StorageLocation, logic);
            ToolTipService.SetToolTip(StoragePower, power);
            RefreshCapacity();
            var entries = await Task.Run(() => CaptureEntry.Scan(logic, power, scan.Token), scan.Token);
            if (_closed || scan.IsCancellationRequested || _cleaning) return;
            _stored = entries;
            FilterStorage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && !scan.IsCancellationRequested) StorageDetails.Text = ex.Message; }
        finally { if (_storageScan == scan) _storageScan = null; }
    }

    private void FilterStorage()
    {
        if (StorageAge.SelectedIndex < 0 || StorageSize.SelectedIndex < 0 || _cleaning) return;
        var idle = _stored.Where(e => !ProtectedRecording(e)).ToArray();
        int days = StorageDays[StorageAge.SelectedIndex];
        _filtered = CaptureEntry.Filter(idle, (CaptureFilter)StorageKind.SelectedIndex,
            days == 0 ? null : DateTime.UtcNow.AddDays(-days), StorageMinimum[StorageSize.SelectedIndex], (CaptureSort)StorageSort.SelectedIndex);
        StorageDetails.Text = $"共 {_stored.Length} 组 · {Size(_stored.Sum(e => e.Bytes))}　筛选 {_filtered.Length} 组 · {Size(_filtered.Sum(e => e.Bytes))}" +
            (idle.Length == _stored.Length ? "" : $"　使用中 {_stored.Length - idle.Length} 组已隐藏") +
            (_filtered.Any(e => e.Interrupted) ? $"　异常中断 {_filtered.Count(e => e.Interrupted)} 组" : "");
        StorageRecords.ItemsSource = _filtered;
        StorageTable.Visibility = ShowFlash(_filtered.Length > 0);
        UpdateStorageSelection();
    }

    private void SelectStorage(object sender, RoutedEventArgs args)
    {
        if (StorageRecords.SelectedItems.Count == StorageRecords.Items.Count) StorageRecords.SelectedItems.Clear();
        else StorageRecords.SelectAll();
    }

    private CaptureEntry[] SelectedRecords() => StorageRecords.SelectedItems.OfType<CaptureEntry>().ToArray();

    private void StorageSelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateStorageSelection();

    private void UpdateStorageSelection()
    {
        var items = SelectedRecords();
        StorageSelected.Text = items.Length == 0 ? "" : $"已选 {items.Length} 组 · {Size(items.Sum(i => i.Bytes))}";
        ReviewStorage.IsEnabled = !_cleaning && !AnalysisBusy && items is [{ Wave: not null }] &&
            (!items[0].IsPower || _nStop == null && !_nBusy);
        DeleteStorage.Content = items.Length > 0 ? "清理选中…" : "清理筛选结果…";
        DeleteStorage.IsEnabled = !_cleaning && _filtered.Length > 0;
    }

    private async void ReviewRecording(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || _cleaning || SelectedRecords() is not [{ Wave: string file } record]) return;
        if (record.IsPower)
        {
            if (_nStop != null || _nBusy) return;
            OpenPower(this, new());
            await LoadPowerAsync(file);
            return;
        }
        OpenLogic(this, new());
        await OpenLogicFile(file);
    }

    private async void CleanRecordings(object sender, RoutedEventArgs args)
    {
        var items = SelectedRecords();
        if (items.Length == 0) items = _filtered;
        if (_cleaning || items.Length == 0) return;
        _cleaning = true;
        UpdateStorageSelection();
        try
        {
            string names = string.Join("\n", items.Take(5).Select(i => i.ToString()));
            if (items.Length > 5) names += $"\n另有 {items.Length - 5} 组";
            var dialog = Dialog($"永久删除 {items.Length} 组采集记录？",
                $"{string.Join("\n", items.Select(i => i.Folder).Distinct())}\n\n{names}\n\n预计释放 {Size(items.Sum(i => i.Bytes))}。删除后无法撤销，引用这些波形的工程将无法重新加载。",
                "永久删除", SettingsLayout);
            dialog.DefaultButton = ContentDialogButton.Close;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
            int removed = 0;
            string? problem = null;
            foreach (var entry in items)
            {
                if (_closed) return;
                if (_windows.Members.Any(w => w.AnalysisBusy) || ProtectedRecording(entry)) { problem = "部分记录正在使用。"; continue; }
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
