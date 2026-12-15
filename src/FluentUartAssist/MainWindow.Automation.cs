using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private LogConsumer? _record, _answer;
    private volatile string _progress = "";
    private bool _exiting, _draining, _captureStopping;
    private Task _captureDrain = Task.CompletedTask;

    private void ClosingWindow(AppWindow window, AppWindowClosingEventArgs e)
    {
        if (_exiting) { e.Cancel = true; return; }
        if (!_busy && _session == null && _job == null && !_captureStopping && _downloading.IsCompleted) return;
        e.Cancel = true;
        _exiting = true;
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

    private async Task<string?> PickOpen(string type)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(type);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task<string?> PickSave(string name, string extension, string description)
    {
        var picker = new FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add(description, new[] { extension });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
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
            if (items.Count + _commands.Count > 500) throw new InvalidDataException("指令库最多保存 500 条。");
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

    private async void CaptureClicked(object sender, RoutedEventArgs args)
    {
        if (_record != null) { await StopCapture(); return; }
        if (_session is not { } session || _captureStopping) return;
        var type = OptionsBox("记录内容", ["原始 RX 字节 (.bin)", "双向 HEX 日志 (.txt)"], 0);
        var dialog = Dialog("连续记录", type, "选择文件");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        bool binary = type.SelectedIndex == 0;
        try
        {
            var path = await PickSave(LogFileName("live"), binary ? ".bin" : ".txt", "串口记录");
            if (path == null || _session != session || _busy) return;
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, true);
            _record = LogConsumer.Record(_vm.Log, stream, binary);
            CaptureIcon.Glyph = "\uE71A";
            CaptureIcon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
            ToolTipService.SetToolTip(Capture, "停止记录 · " + Path.GetFileName(path));
            Notify("正在记录到 " + Path.GetFileName(path) + "。再次点击红色停止按钮结束。", InfoBarSeverity.Informational);
        }
        catch (Exception ex) { Notify("无法启动记录。" + ex.Message); }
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
        ToolTipService.SetToolTip(Capture, "连续写入文件");
        Capture.IsEnabled = _session != null && !_busy;
        if (record.Failure != null) Notify("记录中断，文件可能不完整。" + record.Failure.Message);
        else Notify($"记录已保存，共 {record.ReceivedBytes:N0} B 原始数据。", InfoBarSeverity.Success);
    }

    private async Task StopAnswer()
    {
        if (_answer is not { } active) return;
        _answer = null;
        await active.DisposeAsync();
        if (_closed) return;
        if (active.Failure != null) Notify("自动应答已停止。" + active.Failure.Message);
        UpdateSend();
    }

    private async void CheckAutomation()
    {
        if (_job != null && Preview.Text != _progress) Preview.Text = _progress;
        if (_answer?.Completion.IsCompleted == true) await StopAnswer();
        if (_record?.Completion.IsCompleted == true) await StopCapture();
    }

    private static (ScrollViewer List, Func<CommandSpec[]> Selected) CheckList(IEnumerable<CommandSpec> items, bool reply)
    {
        var list = new StackPanel { Spacing = 4 };
        var checks = new List<(CheckBox Box, CommandSpec Item)>();
        foreach (var item in items)
        {
            string detail = reply ? $"{item.Trigger}  →  {item.Payload}" : item.Payload;
            var check = new CheckBox
            {
                IsChecked = !reply, MaxWidth = 408,
                Content = new TextBlock { Text = $"{item.Name}    {detail.ReplaceLineEndings(" ")}", TextTrimming = TextTrimming.CharacterEllipsis }
            };
            ToolTipService.SetToolTip(check, detail.Length > 180 ? detail[..180] + "…" : detail);
            checks.Add((check, item));
            list.Children.Add(check);
        }
        return (new ScrollViewer { Content = list, MaxHeight = 210, MinWidth = 360 },
            () => [.. checks.Where(p => p.Box.IsChecked == true).Select(p => p.Item)]);
    }

    private async void ToggleAnswer(object sender, RoutedEventArgs args)
    {
        if (_answer != null) { await StopAnswer(); return; }
        if (!CanSend || _session is not { } session) return;
        var rules = _commands.Where(c => c.Trigger.Length > 0).ToList();
        if (rules.Count == 0) { Notify("请在快捷指令的编辑窗口中填写「应答匹配」。", InfoBarSeverity.Informational); return; }
        var (list, selected) = CheckList(rules, true);
        var form = new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = "按字节匹配，按列表顺序取首条命中规则。每 100 ms 最多应答一次。", TextWrapping = TextWrapping.Wrap },
            list
        }};
        if (await Dialog("自动应答", form, "启用").ShowAsync() != ContentDialogResult.Primary || session != _session || !CanSend) return;
        try
        {
            _answer = LogConsumer.Reply(_vm.Log, session, selected());
            UpdateSend();
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private static NumberBox Numeric(string title, int start, int min, int max) => new()
    {
        Header = title, Value = start, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 176
    };

    private void Progress(long sent, long total) => _progress = $"{sent:N0} / {total:N0}";

    private async void StartBatch(object sender, RoutedEventArgs args)
    {
        if (!CanSend || _session is not { } session) return;
        var (list, selected) = CheckList(_commands.Where(c => Groups.SelectedIndex <= 0 || c.Group == Groups.SelectedItem as string), false);
        var interval = Numeric("默认间隔 (ms)", 500, 0, 3600000);
        var times = Numeric("循环次数", 1, 1, 10000);
        var form = new StackPanel { Spacing = 12, Children =
        {
            new TextBlock { Text = "按当前分组中的指令顺序发送。单条指令的非零间隔优先。", TextWrapping = TextWrapping.Wrap },
            list,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { interval, times } }
        }};
        if (await Dialog("批量发送", form, "开始发送").ShowAsync() != ContentDialogResult.Primary || session != _session) return;
        var queue = selected();
        int count = (int)times.Value, ms = (int)interval.Value;
        await RunJob("批量", (s, token) => Transfer.BatchAsync(s, queue, count, ms, Progress, token));
    }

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
