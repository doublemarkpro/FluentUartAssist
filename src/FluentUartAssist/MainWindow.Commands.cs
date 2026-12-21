using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly string _commandsFile = LocalFiles.PathFor("commands.json");
    private readonly List<CommandSpec> _history = [];
    private readonly List<Button> _quickSend = [], _historySend = [];
    private List<CommandSpec> _commands = [];
    private CancellationTokenSource? _job;
    private readonly List<(CommandSpec Command, CheckBox Check)> _libraryChecks = [];
    private bool _editing, _grouping, _loadedLibrary, _compact;
    private string _jobName = "";

    private CommandSpec CurrentCommand() => new("新指令", Draft.Text, (WireFormat)_draftMode,
        (LineEnding)Ending.SelectedIndex, TxEncoding, Escapes.IsChecked == true && _draftMode == 0,
        (Checksum)CheckMode.SelectedIndex);

    private void InitializeLibrary()
    {
        try
        {
            _commands = _windows.Members.FirstOrDefault(w => w._loadedLibrary && !w._closed)?._commands
                ?? CommandSpec.Load(_commandsFile);
        }
        catch (Exception ex) { Notify("无法读取指令库。" + ex.Message); }
        SynchronizePlans(_commands);
        _loadedLibrary = true;
        ReloadGroups();
        InitializeTools();
        ResizeDock();
        Root.SizeChanged += (_, _) => ResizeDock();
        SerialWorkspace.SizeChanged += (_, _) => ResizeDock();
        Records.SizeChanged += (_, _) => PositionDock();
        DraftRow.SizeChanged += (_, _) => ArrangeSendBar();
        ArrangeSendBar();
    }

    private void ResizeDock()
    {
        var layout = SerialToolLayout.Arrange(SerialWorkspace.ActualWidth, _toolWidth);
        _compact = layout.Overlay;
        Dock.Width = layout.PanelWidth;
        Grid.SetColumn(Dock, _compact ? 0 : 1);
        PositionDock();
        CenterEmptyArea();
        Dock.HorizontalAlignment = _compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        bool narrow = LayoutWidth < 710;
        Workspace.Padding = narrow ? new Thickness(8, 0, 8, 8) : new Thickness(16, 0, 16, 8);
        LineTools.Spacing = narrow ? 4 : 8;
        PlotSource.Width = narrow ? 105 : 128;
        VersionLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        SessionLabel.MaxWidth = narrow ? 90 : Root.ActualWidth < 800 ? 116 : 200;
    }

    private void PositionDock()
    {
        // An overlay must leave both the log toolbar and the optional search row accessible.
        var rows = TerminalPanel.RowDefinitions;
        double top = _compact ? TerminalPanel.BorderThickness.Top + rows[0].ActualHeight + rows[1].ActualHeight : 0;
        double bottom = TerminalPanel.BorderThickness.Bottom + rows[3].ActualHeight;
        bool overLog = _compact && TerminalPanel.ActualHeight - top - bottom >= 250;
        Grid.SetRowSpan(Dock, overLog ? 1 : 2);
        Dock.Margin = new Thickness(12, top, 0, overLog ? bottom : 0);
    }

    private void CenterEmptyArea()
    {
        // Only a compact dock overlays the terminal. A wide dock already owns a separate column.
        double covered = _compact && Dock.Visibility == Visibility.Visible ? Dock.Width : 0;
        EmptyArea.Margin = new Thickness(0, 0, covered, 0);
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_grouping && _loadedLibrary) RenderLibrary();
    }

    private void ReloadGroups(string? preferred = null, int appendStart = 0)
    {
        _grouping = true;
        string? before = Groups.SelectedItem as string;
        string? selected = preferred ?? before;
        string[] groups = ["全部分组", .. _commands.Select(c => c.Group).Distinct()];
        if (Groups.ItemsSource is not string[] old || !old.SequenceEqual(groups)) Groups.ItemsSource = groups;
        Groups.SelectedIndex = Math.Max(0, Array.IndexOf(groups, selected));
        _grouping = false;
        RenderLibrary(before == Groups.SelectedItem as string ? appendStart : 0);
    }

    private void ToggleEditing(object sender, RoutedEventArgs args)
    {
        _editing = !_editing;
        RenderLibrary();
    }

    private void RenderLibrary(int appendStart = 0) => RenderCommands(false, appendStart);

    private void RenderCommands(bool history, int appendStart = 0)
    {
        var list = history ? HistoryItems : Library;
        var buttons = history ? _historySend : _quickSend;
        bool editing = !history && _editing;
        if (!history) EndReorder(false);
        if (history || list.Children.FirstOrDefault() is not Grid) appendStart = 0;
        if (appendStart == 0)
        {
            list.Children.Clear();
            buttons.Clear();
            if (!history) _libraryChecks.Clear();
        }
        if (!history)
        {
            LibraryActions.Visibility = ShowFlash(editing);
            Manage.Content = editing ? "完成" : "管理";
        }
        var source = history ? _history : _commands;
        for (int i = appendStart; i < source.Count; i++)
        {
            int index = i;
            var command = source[i];
            if (!history && Groups.SelectedIndex > 0 && command.Group != Groups.SelectedItem as string) continue;
            var row = new Grid { Tag = command, MinHeight = 34, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } } };
            var text = new Grid { ColumnSpacing = 8, ColumnDefinitions =
            {
                new() { Width = new GridLength(4, GridUnitType.Star) },
                new() { Width = new GridLength(5, GridUnitType.Star) }
            } };
            text.Children.Add(new TextBlock { Text = command.Name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis });
            var brief = command.Payload.Length <= 256 ? command.Payload : command.Payload[..256] + "…";
            var value = new TextBlock { Text = brief.ReplaceLineEndings(" "), FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12, Opacity = .75, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(value, 1);
            text.Children.Add(value);
            var select = new Button { Style = (Style)Root.Resources["Tool"], Content = text, Padding = new Thickness(4, 1, 4, 1),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var intent = editing ? "编辑指令" : "填入发送框";
            AutomationProperties.SetName(select, $"{intent} {command.Name}");
            ToolTipService.SetToolTip(select, $"{command.Name}  ·  {intent}\n{brief}");
            select.Click += async (_, _) =>
            {
                if (editing) await EditCommand(command, index);
                else Fill(command);
            };
            var action = new Button { Style = (Style)Root.Resources["Tool"],
                Content = new FontIcon { Glyph = editing ? "\uE74D" : "\uE724", FontSize = 16 } };
            string label = (editing ? "删除 " : "立即发送 ") + command.Name;
            AutomationProperties.SetName(action, label);
            ToolTipService.SetToolTip(action, label);
            if (editing) action.Click += async (_, _) =>
            {
                var confirm = Dialog("删除指令", $"确认删除「{command.Name}」？", "删除");
                if (await confirm.ShowAsync() == ContentDialogResult.Primary)
                {
                    var copy = _commands.ToList();
                    int current = copy.FindIndex(c => ReferenceEquals(c, command));
                    if (current < 0) { Notify("其他窗口已修改或删除该指令，请重新确认。"); return; }
                    copy.RemoveAt(current);
                    SaveLibrary(copy);
                }
            };
            else
            {
                buttons.Add(action);
                action.Click += async (_, _) => await SendOnce(command);
            }
            if (editing)
            {
                row.ColumnDefinitions.Insert(0, new() { Width = GridLength.Auto });
                var check = new CheckBox { MinWidth = 0, Width = 32, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(check, "选择 " + command.Name);
                check.Click += (_, _) => CountSelected();
                _libraryChecks.Add((command, check));
                row.Children.Add(check);
                Grid.SetColumn(select, 1);
            }
            if (!history) AddReorderGrip(row, select, command, list.Children.Count);
            Grid.SetColumn(action, row.ColumnDefinitions.Count - 1);
            row.Children.Add(select);
            row.Children.Add(action);
            list.Children.Add(row);
        }
        if (!history) ShortcutCount.Text = $"{list.Children.Count} 条指令";
        if (list.Children.Count == 0)
            list.Children.Add(new TextBlock { Text = history ? "本次运行尚无发送记录" : "暂无快捷指令",
                Margin = new Thickness(8, 16, 4, 8), Opacity = 0.75, FontSize = 13 });
        if (!history) CountSelected();
        UpdateSend();
    }

    private CommandSpec[] CheckedCommands() => _libraryChecks.Where(p => p.Check.IsChecked == true)
        .Select(p => p.Command).ToArray();

    private void CountSelected()
    {
        int chosen = _libraryChecks.Count(p => p.Check.IsChecked == true);
        int total = _libraryChecks.Count;
        SelectGroupCommands.IsEnabled = total != 0;
        SelectGroupCommands.IsChecked = chosen == 0 ? false : chosen == total ? true : null;
        LibraryCount.Text = $"已选 {chosen}/{total}";
        MoveSelected.IsEnabled = DeleteSelected.IsEnabled = chosen > 0;
    }

    private void SelectVisibleCommands(object sender, RoutedEventArgs args)
    {
        bool select = _libraryChecks.Any(p => p.Check.IsChecked != true);
        foreach (var item in _libraryChecks) item.Check.IsChecked = select;
        CountSelected();
    }

    private async void DeleteCommands(object sender, RoutedEventArgs args)
    {
        var selected = CheckedCommands();
        if (selected.Length == 0) return;
        string names = string.Join("、", selected.Take(5).Select(c => c.Name)) + (selected.Length > 5 ? "…" : "");
        var dialog = Dialog($"删除 {selected.Length} 条指令？",
            $"将从所有会话的指令库、批量发送和自动应答中移除「{names}」。已运行的任务保持原内容。", "删除");
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed)
            ChangeSelected(selected, null);
    }

    private async void MoveCommands(object sender, RoutedEventArgs args)
    {
        var selected = CheckedCommands();
        if (selected.Length == 0) return;
        var destination = new ComboBox
        {
            Header = "选择已有分组或输入新名称", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = _commands.Select(c => c.Group).Distinct().ToArray(), PlaceholderText = "分组名称"
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = Dialog($"移动 {selected.Length} 条指令",
            new StackPanel { Width = 340, Spacing = 8, Children = { destination, error } }, "移动");
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                var group = destination.Text?.Trim() ?? "";
                e.Cancel = !SaveLibrary(CommandLibrary.Change(_commands, selected, group), group);
                if (e.Cancel) error.Text = "无法保存指令库。";
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                e.Cancel = true;
                error.Text = ex.Message;
            }
        };
        await dialog.ShowAsync();
    }

    private void ChangeSelected(CommandSpec[] selected, string? group)
    {
        try { SaveLibrary(CommandLibrary.Change(_commands, selected, group), group); }
        catch (InvalidOperationException ex) { Notify(ex.Message); }
    }

    private void Fill(CommandSpec item)
    {
        SendFormat.SelectedIndex = (int)item.Format;
        SendCharset.SelectedIndex = (int)item.Encoding;
        Ending.SelectedIndex = (int)item.Ending;
        CheckMode.SelectedIndex = (int)item.Check;
        Escapes.IsChecked = item.Escapes;
        Draft.Text = item.Payload;
        ValidateDraft();
        if (_compact) { Dock.Visibility = Visibility.Collapsed; SyncRail(); }
        Draft.Focus(FocusState.Programmatic);
    }

    private ContentDialog Dialog(string title, object content, string primary, FrameworkElement? owner = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = (owner ?? ActiveRoot).XamlRoot, RequestedTheme = Root.ActualTheme, Title = title,
            Content = content, PrimaryButtonText = primary, CloseButtonText = "取消"
        };
        if (_appearance.Accent != null) ApplyPalette(dialog.Resources);
        return dialog;
    }

    private async void NewCommand(object sender, RoutedEventArgs args) =>
        await EditCommand(CurrentCommand() with { Payload = "" });
    private async void SaveCurrent(object sender, RoutedEventArgs args) =>
        await EditCommand(CurrentCommand());

    private static ComboBox OptionsBox(string label, string[] options, int selected) =>
        new() { Header = label, ItemsSource = options, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };

    private bool _commandDialogOpen;

    private async Task EditCommand(CommandSpec seed, int index = -1, bool requireTrigger = false, string? initialGroup = null)
    {
        if (_commandDialogOpen || _closed || _exiting) return;
        EndReorder(false);
        _commandDialogOpen = true;
        try
        {
            if (index < 0 && _commands.Count >= CommandLibrary.Limit)
            {
                Notify(CommandLibrary.FullMessage, InfoBarSeverity.Warning);
                return;
            }
            await ShowCommandEditor(seed, index, requireTrigger, initialGroup);
        }
        catch (Exception ex) { Notify("无法打开指令编辑器。" + ex.Message); }
        finally { _commandDialogOpen = false; }
    }

    private async Task ShowCommandEditor(CommandSpec seed, int index, bool requireTrigger, string? initialGroup)
    {
        var name = new TextBox { Header = "名称", Text = seed.Name, MaxLength = 64 };
        var group = new TextBox { Header = "分组", Text = initialGroup ?? (index < 0 && Groups.SelectedIndex > 0 && Groups.SelectedItem is string selected ? selected : seed.Group), MaxLength = 48 };
        var payload = new TextBox { Header = requireTrigger ? "应答内容" : "发送内容", Text = seed.Payload, AcceptsReturn = true, Height = 74, TextWrapping = TextWrapping.Wrap };
        int hex = Charsets.Labels.Length;
        var format = OptionsBox("格式", [.. Charsets.Labels, "HEX"], seed.Format == WireFormat.Hex ? hex : (int)seed.Encoding);
        var end = OptionsBox("行尾", ["无附加", "CRLF", "LF", "CR"], (int)seed.Ending);
        var crc = OptionsBox("校验", ["无", "CRC-16 / MODBUS", "SUM-8", "XOR-8"], (int)seed.Check);
        var escapes = new CheckBox { Content = "解析转义符", IsChecked = seed.Escapes };
        var trigger = new TextBox { Header = requireTrigger ? "应答匹配（必填）" : "应答匹配（可选）", Text = seed.Trigger, PlaceholderText = "与发送格式相同" };
        var delay = new NumberBox { Header = "间隔 (ms，0 用默认)", Value = seed.DelayMs, Minimum = 0, Maximum = 3600000 };
        var count = new NumberBox { Header = "批量单条重复次数", Minimum = 1, Maximum = 10000, Value = seed.RepeatCount };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Spacing = 10, Width = 378 };
        void Pair(FrameworkElement a, FrameworkElement b)
        {
            var grid = new Grid { ColumnSpacing = 10, ColumnDefinitions = { new(), new() } };
            Grid.SetColumn(b, 1);
            grid.Children.Add(a);
            grid.Children.Add(b);
            form.Children.Add(grid);
        }
        Pair(name, group);
        if (requireTrigger) form.Children.Add(trigger);
        form.Children.Add(payload);
        Pair(format, end);
        Pair(crc, escapes);
        if (!requireTrigger)
        {
            form.Children.Add(trigger);
            Pair(delay, count);
        }
        var content = new Grid { RowDefinitions = { new(), new() { Height = GridLength.Auto } },
            MaxHeight = Math.Max(260, Root.ActualHeight - 240) };
        content.Children.Add(new ScrollViewer { Content = form });
        Grid.SetRow(error, 1);
        content.Children.Add(error);
        var dialog = Dialog((index < 0 ? "新建" : "编辑") + (requireTrigger ? "应答规则" : "快捷指令"), content, "保存");
        CommandSpec? saved = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!ValidNumber(delay) || !ValidNumber(count))
            {
                error.Text = "间隔和次数须为有效整数。";
                args.Cancel = true;
                return;
            }
            var item = new CommandSpec(name.Text.Trim(), payload.Text,
                format.SelectedIndex == hex ? WireFormat.Hex : WireFormat.Text, (LineEnding)end.SelectedIndex,
                format.SelectedIndex == hex ? Charset.Utf8 : (Charset)format.SelectedIndex, format.SelectedIndex != hex && escapes.IsChecked == true,
                (Checksum)crc.SelectedIndex, group.Text.Trim(), trigger.Text, (int)delay.Value, (int)count.Value);
            var built = item.Build();
            if ((requireTrigger || item.Trigger.Length > 0) && item.Pattern().Bytes.Length is 0 or > 1024)
            {
                error.Text = "匹配内容须为有效的 1 至 1024 字节。";
                args.Cancel = true;
                return;
            }
            if (item.Group.Length == 0 || item.Group == "全部分组" || item.Name.Length == 0 || built.Bytes.Length == 0)
            {
                error.Text = item.Name.Length == 0 ? "请填写指令名称。" :
                    item.Group.Length == 0 || item.Group == "全部分组" ? "请填写分组名称，不能使用“全部分组”。" :
                    built.Error ?? (requireTrigger ? "请填写应答内容。" : "请填写发送内容。");
                args.Cancel = true;
                return;
            }
            var copy = _commands.ToList();
            if (index < 0) copy.Add(item);
            else
            {
                int current = copy.FindIndex(c => ReferenceEquals(c, seed));
                if (current < 0)
                {
                    error.Text = "其他窗口已修改或删除该指令。请取消并重新选择。";
                    args.Cancel = true;
                    return;
                }
                copy[current] = item;
            }
            string? preferred = index < 0 && _tool == ToolPane.Library && Groups.SelectedIndex == 0 ? null : item.Group;
            if (!SaveLibrary(copy, preferred, message => error.Text = message)) args.Cancel = true;
            else saved = item;
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || saved == null) return;
        if (_tool is ToolPane.Batch or ToolPane.Answer) Editor(_tool).SelectPlanRow(saved);
        else if (_tool == ToolPane.Library && Dock.Visibility == Visibility.Visible)
            DispatcherQueue.TryEnqueue(() => RevealCommand(saved));
    }

    private async void RevealCommand(CommandSpec saved)
    {
        if (_closed || _exiting || LibraryPage.Visibility != Visibility.Visible) return;
        var row = Library.Children.OfType<Grid>().FirstOrDefault(r => ReferenceEquals(r.Tag, saved));
        if (row == null) return;
        // Let the dialog restore focus before bringing the newly appended row into view.
        LibraryScroll.UpdateLayout();
        row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        row.BorderBrush = AccentChip.Background;
        await Task.Delay(2000);
        if (!_closed && !_exiting && row.Parent == Library && (_reorder is not { Active: true } drag || drag.Rows[drag.From] != row))
            row.ClearValue(Grid.BorderBrushProperty);
    }

    private bool SaveLibrary(List<CommandSpec> copy, string? group = null, Action<string>? onFailure = null)
    {
        if (_closed || _exiting) return false;
        onFailure ??= message => Notify(message);
        if (copy.Count > CommandLibrary.Limit && copy.Count > _commands.Count) { onFailure(CommandLibrary.FullMessage); return false; }
        int appendStart = CommandLibrary.AppendStart(_commands, copy);
        try { LocalFiles.Save(_commandsFile, copy); }
        catch (Exception ex) { onFailure("保存指令失败。" + ex.Message); return false; }
        foreach (var window in _windows.Members.Where(w => w._loadedLibrary && !w._closed && !w._exiting))
        {
            window.SynchronizePlans(copy);
            window._commands = copy;
            window.ReloadGroups(window == this ? group : null, appendStart);
            foreach (var pane in new[] { ToolPane.Batch, ToolPane.Answer })
            {
                var editor = window.Editor(pane);
                if (editor.Page.Visibility == Visibility.Visible) editor.BuildPlan(window == this ? group : null);
            }
        }
        return true;
    }

    private void OptionChanged(object sender, RoutedEventArgs args) => ValidateDraft();

    private void Remember(CommandSpec command)
    {
        var entry = command with { Name = $"{DateTime.Now:HH:mm:ss}  ·  {command.Format}" };
        _history.RemoveAll(c => c with { Name = entry.Name } == entry);
        _history.Insert(0, entry);
        if (_history.Count > 50) _history.RemoveAt(50);
        if (_floating.ContainsKey(HistoryPage) || (_tool == ToolPane.History && Dock.Visibility == Visibility.Visible))
            RenderCommands(true);
    }

    private bool CanSend => !_flashPortReserved && !_slaveSerial && !_busSerial && !_busy && !_sending && _job == null && _session != null && !_closed && !_exiting;

    private void UpdateSend()
    {
        StopFromUpdate.Visibility = StopSending.Visibility = _job != null ? Visibility.Visible : Visibility.Collapsed;
        SyncRail();
        UpdateBus();
        Send.IsEnabled = _job != null || CanSend && _packet.Bytes.Length > 0;
        FileSend.IsEnabled = CanSend && _answer == null;
        StopReply.Visibility = _answer == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateCaptureEnabled();
        Repeat.IsChecked = _answer != null ? false : Repeat.IsChecked;
        SaveCommand.IsEnabled = _packet.Bytes.Length > 0;
        string sendText = Repeat.IsChecked == true ? "开始定时" : "发送";
        SendLabel.Text = _job != null ? "停止" + _jobName :
            _inputLines > 1 ? $"{sendText} {_inputLines} 行" : sendText;
        Repeat.IsEnabled = _answer == null && _job == null;
        CheckMode.IsEnabled = SendFormat.IsEnabled = Ending.IsEnabled = _job == null;
        Draft.IsReadOnly = _job != null;
        SendCharset.IsEnabled = Escapes.IsEnabled = _job == null && _draftMode == 0;
        RepeatInterval.IsEnabled = _job == null && Repeat.IsChecked == true;
        SendCharset.Visibility = _draftMode == 0 ? Visibility.Visible : Visibility.Collapsed;
        DraftClear.IsEnabled = _job == null && Draft.Text.Length != 0;
        ShowSendOptions();
        foreach (var button in _quickSend) button.IsEnabled = CanSend;
        foreach (var button in _historySend) button.IsEnabled = CanSend;
        UpdateTools();
    }

    private async Task RunJob(string name, Func<SerialSession, CancellationToken, Task> run)
    {
        if (!CanSend || _session is not { } session) return;
        using var job = new CancellationTokenSource();
        FollowManualSend();
        _job = job;
        _jobName = name;
        _progress = "";
        UpdateSend();
        try
        {
            await run(session, job.Token);
            if (!_closed) Notify(name + "完成。" + _progress, InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Notify(name + "失败。" + ex.Message); }
        finally
        {
            _job = null;
            if (!_closed) { ValidateDraft(); UpdateSend(); }
        }
    }

    private async Task SendOnce(CommandSpec command)
    {
        if (!CanSend || _session is not { } session) return;
        var packet = command.Build();
        if (packet.Bytes.Length == 0) { Notify(packet.Error ?? "请输入内容"); return; }
        _sending = true;
        UpdateSend();
        try
        {
            await session.SendAsync(packet.Bytes);
            if (!_closed) { FollowManualSend(); Remember(command); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Notify("发送失败。" + ex.Message); }
        finally
        {
            _sending = false;
            if (!_closed) { UpdateSend(); Tick(); }
        }
    }

    private async Task SendPacketAsync()
    {
        if (_job != null) { _job.Cancel(); return; }
        if (!Send.IsEnabled) return;
        var command = CurrentCommand();
        if (Repeat.IsChecked != true) { await SendOnce(command); return; }
        if (!double.IsFinite(RepeatInterval.Value)) { Notify("请输入发送间隔"); return; }
        int interval = (int)RepeatInterval.Value;
        var bytes = _packet.Bytes;
        await RunJob("定时", (session, token) => Transmissions.RepeatAsync(session, bytes, interval, token));
    }
}
