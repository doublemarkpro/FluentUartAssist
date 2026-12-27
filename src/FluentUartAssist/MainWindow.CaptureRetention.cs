using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static FluentUartAssist.Core.RecordingPlan;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private CaptureRetention _retention = new();
    private readonly DispatcherTimer _retentionTimer = new();
    private CancellationTokenSource? _retentionScan;
    private string _retentionReport = "";

    private void StartRetentionSchedule()
    {
        _retentionTimer.Tick += (_, _) => RunRetention();
        if (_retention.Enabled) ScheduleRetention(TimeSpan.FromSeconds(15));
    }

    private void ScheduleRetention(TimeSpan delay)
    {
        _retentionTimer.Stop();
        if (_closed || !_retention.Enabled) return;
        _retentionTimer.Interval = delay;
        _retentionTimer.Start();
    }

    private void UpdateRetentionSummary()
    {
        string kind = _retention.LogicFolder.Length == 0 ? "电源" : _retention.PowerFolder.Length == 0 ? "逻辑" : "逻辑及电源";
        RetentionOff.Visibility = ShowFlash(_retention.Enabled);
        RetentionSummary.Text = _retention.Enabled ? $"自动清理 · {kind} · 保留 {_retention.Days} 天" : "自动清理已关闭";
        RetentionResult.Text = _retentionReport.Length > 0 ? _retentionReport : _retention.Enabled
            ? "启动后及运行期间每天检查，跳过异常中断和使用中的记录。"
            : "仅管理本软件生成的采集记录。日期筛选按最后写入时间计算。";
    }

    private void DisableRetention(object sender, RoutedEventArgs args)
    {
        _retentionTimer.Stop();
        _retentionScan?.Cancel();
        _retention = new(_retention.Days);
        _retentionReport = "";
        SavePreferences();
        UpdateRetentionSummary();
    }

    private async void ConfigureRetention(object sender, RoutedEventArgs args)
    {
        if (_cleaning || _closed) return;
        try
        {
            string logic = SampleFolder.Text, power = PowerFolder;
            var days = new TextBox { Header = "保留天数（1–3650）", Text = _retention.Days.ToString(), MaxLength = 5 };
            var includeLogic = new CheckBox { Content = "逻辑分析仪", IsChecked = !_retention.Enabled || _retention.LogicFolder.Length > 0 };
            var includePower = new CheckBox { Content = "电源分析仪 DLOG", IsChecked = _retention.PowerFolder.Length > 0 };
            var body = new StackPanel { Spacing = 6, Width = 388 };
            var info = new TextBlock { TextWrapping = TextWrapping.Wrap };
            body.Children.Add(days);
            body.Children.Add(new TextBlock { Text = "按下列当前目录清理，不受列表筛选条件影响。", TextWrapping = TextWrapping.Wrap });
            foreach (var (check, folder) in new[] { (includeLogic, logic), (includePower, power) })
            {
                body.Children.Add(check);
                body.Children.Add(new TextBlock { Text = folder, TextWrapping = TextWrapping.Wrap, Style = (Style)Root.Resources["Caption"] });
            }
            body.Children.Add(info);
            body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
                "确认后立即检查，此后每次启动和运行期间每天检查。永久删除超过保留天数的记录，跳过异常中断和使用中的记录。已保存的工程可能仍引用这些文件，请先备份。" });
            var dialog = Dialog("自动清理采集记录", body, "启用并清理", SettingsLayout);
            dialog.DefaultButton = ContentDialogButton.Close;
            CaptureRetention? selected = null;
            void Validate()
            {
                bool ok = int.TryParse(days.Text.Trim(), out int count) && count is >= 1 and <= 3650;
                selected = new(count, includeLogic.IsChecked == true ? logic : "", includePower.IsChecked == true ? power : "");
                dialog.IsPrimaryButtonEnabled = ok && selected.Enabled;
                if (!dialog.IsPrimaryButtonEnabled)
                {
                    info.Text = !ok ? "请输入 1 至 3650 之间的整数。" : "请选择要管理的采集目录。";
                    return;
                }
                var now = DateTime.UtcNow;
                info.Text = $"将清理最后写入时间早于 {now.AddDays(-count).ToLocalTime():yyyy-MM-dd HH:mm} 的记录。";
                if (_storageScan == null && logic == _storageLogic && power == _storagePower && _stored.Length > 0)
                {
                    var matches = _stored.Where(e => selected.Includes(e, now) && !ProtectedRecording(e)).ToArray();
                    info.Text += $"\n按当前列表估算，可清理 {matches.Length} 组 · {Size(matches.Sum(e => e.Bytes))}。";
                }
            }
            days.TextChanged += (_, _) => Validate();
            includeLogic.Click += (_, _) => Validate();
            includePower.Click += (_, _) => Validate();
            Validate();
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || selected is not { Enabled: true } || _closed) return;
            _retentionScan?.Cancel();
            _retention = selected;
            _retentionReport = "";
            SavePreferences();
            UpdateRetentionSummary();
            RunRetention();
        }
        catch (Exception ex) { if (!_closed) Notify("无法设置自动清理。" + ex.Message); }
    }

    private bool StorageBusy => _windows.Members.Any(w => w._cleaning || w.AnalysisBusy || w._nStop != null || w._exiting);

    private async void RunRetention()
    {
        _retentionTimer.Stop();
        var rule = _retention;
        if (_closed || !rule.Enabled) return;
        if (_retentionScan != null || StorageBusy)
        {
            _retentionReport = "采集或分析任务进行中，稍后重试。";
            UpdateRetentionSummary();
            ScheduleRetention(TimeSpan.FromMinutes(5));
            return;
        }
        using var scan = _retentionScan = new CancellationTokenSource();
        bool retry = false;
        int removed = 0, skipped = 0;
        long bytes = 0;
        try
        {
            bool Matches() => (rule.LogicFolder == "" || rule.LogicFolder == SampleFolder.Text) &&
                (rule.PowerFolder == "" || rule.PowerFolder == PowerFolder);
            if (!Matches()) { _retentionReport = "目录已更改，自动清理暂停。请重新设置。"; return; }
            var entries = await Task.Run(() => CaptureEntry.Scan(rule.LogicFolder, rule.PowerFolder, scan.Token), scan.Token);
            var now = DateTime.UtcNow;
            foreach (var entry in entries.Where(e => rule.Includes(e, now)))
            {
                if (_closed || scan.IsCancellationRequested || rule != _retention) return;
                if (StorageBusy || !Matches()) { retry = true; break; }
                if (ProtectedRecording(entry)) { skipped++; continue; }
                try
                {
                    await Task.Run(entry.Delete, scan.Token);
                    bytes += entry.Bytes;
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
            if (!scan.IsCancellationRequested)
                _retentionReport = $"{DateTime.Now:MM-dd HH:mm}　已清理 {removed} 组 · {Size(bytes)}" +
                    (skipped > 0 ? $" · 跳过 {skipped} 组" : "") + (retry ? " · 稍后继续" : "");
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        catch (Exception ex) { _retentionReport = "自动清理未完成。" + ex.Message; }
        finally
        {
            _retentionScan = null;
            if (!_closed)
            {
                UpdateRetentionSummary();
                if (removed > 0) ReloadStorage();
                ScheduleRetention(retry || scan.IsCancellationRequested ? TimeSpan.FromMinutes(5) : TimeSpan.FromDays(1));
            }
        }
    }
}
