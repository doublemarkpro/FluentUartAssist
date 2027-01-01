using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private LogConsumer? _record, _answer;
    private volatile string _progress = "";
    private bool _exiting, _draining, _captureStarting, _captureStopping;
    private static readonly string[] CaptureLabels = ["双向文本 (.txt)", "双向 HEX (.txt)", "仅接收原始字节 (.bin)"];
    private string _captureFolder = "", _captureName = "";
    private Task _captureDrain = Task.CompletedTask;

    private void ClosingWindow(AppWindow window, AppWindowClosingEventArgs e)
    {
        if (_nBusy) { e.Cancel = true; Notify("请等待电源仪器操作结束。"); return; }
        if (_dataWork != null) { e.Cancel = true; Notify("请等待数据文件任务完成，或点击取消。"); return; }
        if (_benchRecording || _changingReplay || _projectBusy)
        {
            e.Cancel = true;
            Notify(_benchRecording ? "请先在联合调试中停止记录并保存日志。" : "正在处理工程或日志，请稍候。");
            return;
        }
        if (_flashTask != null || _lyLink?.FlashRunning == true) { e.Cancel = true; Notify("请等待烧录任务结束后再关闭窗口。"); return; }
        if (_lyLink?.RequiresWait == true) { e.Cancel = true; Notify("请先完成 LY-Link 导出或关闭对话框。"); return; }
        if (_exiting) { e.Cancel = true; return; }
        if (_unsavedReplay)
        {
            e.Cancel = true;
            _changingReplay = true;
            DispatcherQueue.TryEnqueue(ConfirmDiscardAndClose);
            return;
        }
        if (_bluetooth?.Exporting == true) { e.Cancel = true; Notify("请等待蓝牙日志导出完成。"); return; }
        if (_nStop == null && _bluetooth == null && _sampleStop == null && _netCancel == null && _wireRun == null && _wireDrain.IsCompleted && _slave == null && _slaveDrain.IsCompleted && _busCancel == null && _csv == null && _csvDrain.IsCompleted && !_busy && _session == null && _job == null && !_captureStopping && _downloading.IsCompleted) return;
        e.Cancel = true;
        BeginExit();
    }

    private async void ConfirmDiscardAndClose()
    {
        try
        {
            var dialog = Dialog("放弃未保存的联合日志？", "关闭后将丢失本次记录。要保留数据，请取消并在「联合调试」中保存日志或工作台工程。", "放弃并退出", Root);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
            if (_flashTask != null || _projectBusy) { Notify("请等待当前任务结束后再关闭窗口。"); return; }
            _unsavedReplay = false;
            BeginExit();
        }
        catch (Exception ex) { Notify("请先关闭对话框，再退出。" + ex.Message); }
        finally { _changingReplay = false; }
    }

    private void BeginExit()
    {
        if (_closed || _exiting) return;
        if (_lyLink?.FlashRunning == true) { Notify("请先结束 LY-Link 烧录任务。"); return; }
        if (_lyLink?.RequiresWait == true) { Notify("请先完成 LY-Link 导出或关闭对话框。"); return; }
        _exiting = true;
        DisposeLyLink();
        if (_networkWindow != null) _networkWindow.Surface.IsHitTestVisible = false;
        foreach (var entry in _floating.Values) entry.Window.Surface.IsHitTestVisible = false;
        Root.IsHitTestVisible = false;
        _display.Stop();
        _devices.Stop();
        _plotTimer.Stop();
        _job?.Cancel();
        _updateTask?.Cancel();
        FinishPendingClose();
    }

    // An in-flight connection change calls this again when its device operation finishes.
    private async void FinishPendingClose()
    {
        if (!_exiting || _busy || _draining || _closed) return;
        _draining = true;
        _nStop?.Cancel();
        await _nDrain;
        if (_bluetooth != null) await _bluetooth.StopAsync();
        _sampleStop?.Cancel();
        await _samplingDrain;
        _netCancel?.Cancel();
        await _netLifetime;
        await StopWire();
        await StopBus();
        await StopSlave();
        _tcp?.Dispose();
        await CloseCsv();
        await StopAnswer();
        if (_session is { } session)
        {
            await session.DisposeAsync();
            _session = null;
        }
        await StopCapture();
        await _downloading;
        DispatcherQueue.TryEnqueue(() =>
        {
            AppWindow.Closing -= ClosingWindow;
            Close();
        });
    }

    private async Task<string?> PickOpen(params string[] types)
    {
        var picker = new FileOpenPicker();
        foreach (string type in types) picker.FileTypeFilter.Add(type);
        InitializeWithWindow.Initialize(picker, ActiveHandle);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task<string?> PickSave(string name, string extension, string description)
    {
        var picker = new FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add(description, new[] { extension });
        InitializeWithWindow.Initialize(picker, ActiveHandle);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async void ImportCsv(object sender, RoutedEventArgs args)
    {
        try
        {
            string? path = await PickOpen(".csv");
            if (path == null) return;
            if (new FileInfo(path).Length > 4194304) throw new InvalidDataException("CSV 超过 4 MiB");
            var items = CommandCsv.Read(await File.ReadAllBytesAsync(path));
            if (items.Count + _commands.Count > CommandLibrary.Limit) throw new InvalidDataException("指令库最多保存 500 条。");
            var first = items[0];
            var preview = $"将追加 {items.Count} 条指令，保留现有内容。导入后不会自动发送或启用应答。\n\n"
                + $"首条 · {first.Name}   {first.Format}\n" + Packet.FormatHex(first.Build().Bytes.Take(48).ToArray());
            if (await Dialog("导入指令", preview, "导入").ShowAsync() == ContentDialogResult.Primary)
                if (SaveLibrary([.. _commands, .. items], "全部分组")) Notify($"已导入 {items.Count} 条指令。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("导入失败。" + ex.Message); }
    }

    private async void ExportCsv(object sender, RoutedEventArgs args)
    {
        try
        {
            var path = await PickSave("UART-Commands", ".csv", "快捷指令和应答规则");
            if (path == null) return;
            await File.WriteAllTextAsync(path, CommandCsv.Write(_commands), new UTF8Encoding(true));
            Notify("指令库已导出到 " + Path.GetFileName(path), InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("导出失败。" + ex.Message); }
    }

    private async void ChooseCaptureFolder(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, ActiveHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null || _closed || _exiting) return;
            if (!Path.IsPathFullyQualified(folder.Path)) { Notify("请选择有文件系统路径的目录。"); return; }
            SetCaptureFolder(folder.Path);
        }
        catch (Exception ex) { Notify("无法选择记录目录。" + ex.Message); }
    }

    private void ClearCaptureFolder(object sender, RoutedEventArgs args) => SetCaptureFolder("");

    private void SetCaptureFolder(string folder)
    {
        _captureFolder = folder;
        UpdateCaptureSettings();
        SavePreferences();
    }

    private void CaptureModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || CaptureMode.SelectedIndex < 0) return;
        UpdateCaptureSettings();
        SavePreferences();
    }

    private void UpdateCaptureSettings()
    {
        bool preset = _captureFolder.Length > 0;
        CaptureLocation.Text = preset ? _captureFolder : "每次手动选择文件";
        ClearCaptureLocation.IsEnabled = preset;
        if (_record != null || _captureStopping) return;
        AutomationProperties.SetName(Capture, "开始连续记录");
        ToolTipService.SetToolTip(Capture, preset
            ? $"开始连续记录 · {CaptureMode.SelectedItem}\n{_captureFolder}"
            : "开始连续记录 · 可在「设置 → 串口连续记录」预设保存目录");
    }

    private void UpdateCaptureEnabled() =>
        Capture.IsEnabled = _session != null && !_busy && !_captureStarting && !_captureStopping;

    private async void CaptureClicked(object sender, RoutedEventArgs args)
    {
        if (_record != null) { await StopCapture(); return; }
        if (_session is not { } session || _captureStarting || _captureStopping || _busy || _exiting) return;
        _captureStarting = true;
        UpdateCaptureEnabled();
        try
        {
            var format = (CaptureFormat)CaptureMode.SelectedIndex;
            string folder = _captureFolder;
            Task<FileStream> opening;
            if (folder.Length == 0)
            {
                var type = OptionsBox("记录内容", CaptureLabels, (int)format);
                var form = new StackPanel { Spacing = 12, Children =
                {
                    type, new TextBlock { Text = "可在「设置 → 串口连续记录」预设保存目录。", TextWrapping = TextWrapping.Wrap }
                }};
                if (await Dialog("连续记录", form, "选择文件").ShowAsync() != ContentDialogResult.Primary ||
                    _closed || _exiting || _session != session || _busy) return;
                format = (CaptureFormat)type.SelectedIndex;
                var path = await PickSave(LogFileName("live"), CaptureFile.Extension(format), "串口记录");
                if (path == null || _closed || _exiting || _session != session || _busy) return;
                opening = Task.Run(() => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, true));
            }
            else
            {
                var start = DateTime.Now;
                opening = Task.Run(() => CaptureFile.Create(folder, _slot, session.Options.PortName, start, format));
            }
            _captureName = "";
            var record = _record = LogConsumer.Record(_vm.Log, opening, format, RxEncoding, TxEncoding);
            FileStream stream;
            try { stream = await opening; }
            catch { await StopCapture(); return; }
            if (_record != record || _closed || _exiting) return;
            _captureName = Path.GetFileName(stream.Name);
            CaptureIcon.Glyph = "\uE71A";
            CaptureIcon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
            AutomationProperties.SetName(Capture, "停止连续记录");
            ToolTipService.SetToolTip(Capture, $"停止记录 · {CaptureLabels[(int)format]}\n{stream.Name}");
            Notify($"正在记录 · {_captureName}", InfoBarSeverity.Informational);
        }
        catch (Exception ex) { Notify("无法启动记录，请检查保存目录和写入权限。" + ex.Message); }
        finally
        {
            _captureStarting = false;
            if (!_closed) UpdateCaptureEnabled();
        }
    }

    private async Task StopCapture()
    {
        if (_record is not { } record) { await _captureDrain; return; }
        _record = null;
        _captureStopping = true;
        Capture.IsEnabled = false;
        _captureDrain = record.DisposeAsync().AsTask();
        await _captureDrain;
        _captureStopping = false;
        if (_closed) return;
        CaptureIcon.Glyph = "\uE7C8";
        CaptureIcon.ClearValue(FontIcon.ForegroundProperty);
        UpdateCaptureSettings();
        UpdateCaptureEnabled();
        if (record.Failure != null)
            Notify((_captureName.Length == 0 ? "无法启动记录，请检查保存目录和写入权限。" : "记录中断，文件可能不完整。") + record.Failure.Message);
        else Notify($"已保存 {(_captureName.Length == 0 ? "本次记录" : _captureName)}，共 {record.ReceivedBytes:N0} B 原始数据。", InfoBarSeverity.Success);
    }

    private async void StopReplyClicked(object sender, RoutedEventArgs args) => await StopAnswer();

    private async Task StopAnswer()
    {
        if (_answer is not { } active) return;
        _answer = null;
        await active.DisposeAsync();
        if (_closed) return;
        _runningRules = [];
        if (_toolsReady) _replyEditor.BuildPlan();
        if (active.Failure != null) Notify("自动应答已停止。" + active.Failure.Message);
        UpdateSend();
    }

    private async void CheckAutomation()
    {
        if (_job != null && Preview.Text != _progress) Preview.Text = _progress;
        if (_toolsReady && _batchEditor.PlanRunning) _batchEditor.ShowPlanProgress();
        if (_toolsReady && _replyEditor.PlanRunning) _replyEditor.ShowPlanProgress();
        if (_answer?.Completion.IsCompleted == true) await StopAnswer();
        if (_record?.Completion.IsCompleted == true) await StopCapture();
    }

    private static NumberBox Numeric(string title, int start, int min, int max) => new()
    {
        Header = title, Value = start, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 176
    };

    private void Progress(long sent, long total) => _progress = $"{sent:N0} / {total:N0}";

    private async void StartFile(object sender, RoutedEventArgs args)
    {
        if (!CanSend || _session is not { } session) return;
        try
        {
            var path = await PickOpen("*");
            if (path == null || session != _session) return;
            var file = new FileInfo(path);
            var chunk = Numeric("分包大小 (B)", 256, 1, 4096);
            var delay = Numeric("包间隔 (ms)", 50, 0, 3600000);
            var form = new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { Text = $"{file.Name}\n{file.Length:N0} B  →  {session.Options.PortName}", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "按原始字节分包发送，不附加行尾或校验。" },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { chunk, delay } }
            }};
            if (await Dialog("发送文件", form, "开始发送").ShowAsync() != ContentDialogResult.Primary || session != _session) return;
            int bytes = (int)chunk.Value, interval = (int)delay.Value;
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            await RunJob("文件", (s, token) => Transfer.FileAsync(s, input, bytes, interval, Progress, token));
        }
        catch (Exception ex) { Notify("无法发送文件。" + ex.Message); }
    }
}
