using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const int DockBreakpoint = 1050;
    private readonly string _commandsFile = LocalFiles.PathFor("commands.json");
    private readonly List<CommandSpec> _history = [];
    private readonly List<Button> _quickSend = [];
    private List<CommandSpec> _commands = [];
    private CancellationTokenSource? _job;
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
        _loadedLibrary = true;
        ReloadGroups();
        ResizeDock(true);
        Root.SizeChanged += (_, _) => ResizeDock(false);
    }

    private void ResizeDock(bool first)
    {
        bool compact = Root.ActualWidth < DockBreakpoint;
        if (first || compact != _compact)
        {
            Dock.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            _compact = compact;
        }
        Grid.SetColumn(Dock, compact ? 0 : 1);
        Dock.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        bool narrow = Root.ActualWidth < 710;
        Workspace.Padding = narrow ? new Thickness(8, 0, 8, 8) : new Thickness(16, 0, 16, 16);
        Ports.Width = narrow ? 125 : Root.ActualWidth < 870 ? 144 : 185;
        LogTools.Spacing = narrow ? 2 : 5;
        LineTools.Spacing = narrow ? 4 : 8;
        SendOptions.Spacing = narrow ? 6 : 12;
        PlotSource.Width = narrow ? 105 : 128;
        PlotRange.Width = narrow ? 122 : 134;
        PauseLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        VersionLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Heading.Visibility = Root.ActualWidth < 772 ? Visibility.Collapsed : Visibility.Visible;
        SessionLabel.MaxWidth = narrow ? 90 : Root.ActualWidth < 800 ? 116 : 200;
        ShortcutLabel.Visibility = Root.ActualWidth < 940 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleDock(object sender, RoutedEventArgs args) =>
        Dock.Visibility = Dock.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private bool ShowingHistory => LibraryTab.SelectedItem == Recents;

    private void LibraryChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_loadedLibrary) return;
        _editing = false;
        RenderLibrary();
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_grouping && _loadedLibrary) RenderLibrary();
    }

    private void ReloadGroups(string? preferred = null)
    {
        _grouping = true;
        string? selected = preferred ?? Groups.SelectedItem as string;
        string[] groups = ["全部分组", .. _commands.Select(c => c.Group).Distinct()];
        Groups.ItemsSource = groups;
        Groups.SelectedItem = groups.Contains(selected) ? selected : groups[0];
        _grouping = false;
        RenderLibrary();
    }

    private void ToggleEditing(object sender, RoutedEventArgs args)
    {
        _editing = !_editing;
        RenderLibrary();
    }

    private void RenderLibrary()
    {
        Library.Children.Clear();
        _quickSend.Clear();
        bool history = ShowingHistory;
        CsvMenu.Visibility = Groups.Visibility = AddCommand.Visibility = Manage.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        Manage.Content = _editing ? "完成" : "管理";
        var source = history ? _history : _commands;
        for (int i = 0; i < source.Count; i++)
        {
            int index = i;
            var command = source[i];
            if (!history && Groups.SelectedIndex > 0 && command.Group != Groups.SelectedItem as string) continue;
            var row = new Grid { ColumnDefinitions = { new(), new() { Width = GridLength.Auto } } };
            var text = new StackPanel { Spacing = 4 };
            text.Children.Add(new TextBlock { Text = command.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock
            {
                Text = command.Payload.ReplaceLineEndings(" "), FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Opacity = 0.72, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis
            });
            var select = new Button { Style = (Style)Root.Resources["Tool"], Content = text, Padding = new Thickness(9),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(select, _editing ? "编辑指令" : "填入发送框");
            select.Click += async (_, _) =>
            {
                if (_editing) await EditCommand(command, index);
                else Fill(command);
            };
            var action = new Button { Style = (Style)Root.Resources["Tool"],
                Content = new FontIcon { Glyph = _editing ? "\uE74D" : "\uE724", FontSize = 16 } };
            string label = (_editing ? "删除 " : "立即发送 ") + command.Name;
            AutomationProperties.SetName(action, label);
            ToolTipService.SetToolTip(action, label);
            if (_editing) action.Click += async (_, _) =>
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
                _quickSend.Add(action);
                action.Click += async (_, _) => await SendOnce(command);
            }
            Grid.SetColumn(action, 1);
            row.Children.Add(select);
            row.Children.Add(action);
            Library.Children.Add(row);
        }
        if (Library.Children.Count == 0)
            Library.Children.Add(new TextBlock { Text = history ? "本次运行尚无发送记录" : "暂无快捷指令",
                Margin = new Thickness(8, 16, 4, 8), Opacity = 0.75, FontSize = 13 });
        UpdateSend();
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
        if (_compact) Dock.Visibility = Visibility.Collapsed;
        Draft.Focus(FocusState.Programmatic);
    }

    private ContentDialog Dialog(string title, object content, string primary) => new()
    {
        XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title,
        Content = content, PrimaryButtonText = primary, CloseButtonText = "取消"
    };

    private async void NewCommand(object sender, RoutedEventArgs args) =>
        await EditCommand(CurrentCommand() with { Payload = "" });
    private async void SaveCurrent(object sender, RoutedEventArgs args) =>
        await EditCommand(CurrentCommand());

    private static ComboBox OptionsBox(string label, string[] options, int selected) =>
        new() { Header = label, ItemsSource = options, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };

    private async Task EditCommand(CommandSpec seed, int index = -1)
    {
        var name = new TextBox { Header = "名称", Text = seed.Name, MaxLength = 64 };
        var group = new TextBox { Header = "分组", Text = index < 0 && Groups.SelectedIndex > 0 ? (string)Groups.SelectedItem : seed.Group, MaxLength = 48 };
        var payload = new TextBox { Header = "发送内容", Text = seed.Payload, AcceptsReturn = true, Height = 74, TextWrapping = TextWrapping.Wrap };
        var format = OptionsBox("格式", ["UTF-8", "GBK", "HEX"], seed.Format == WireFormat.Hex ? 2 : (int)seed.Encoding);
        var end = OptionsBox("行尾", ["无附加", "CRLF", "LF", "CR"], (int)seed.Ending);
        var crc = OptionsBox("校验", ["无", "CRC-16 / MODBUS", "SUM-8", "XOR-8"], (int)seed.Check);
        var escapes = new CheckBox { Content = "解析转义符", IsChecked = seed.Escapes };
        var trigger = new TextBox { Header = "应答匹配（可选）", Text = seed.Trigger, PlaceholderText = "与发送格式相同" };
        var delay = new NumberBox { Header = "批量间隔 (ms，0 为默认)", Value = seed.DelayMs, Minimum = 0, Maximum = 3600000 };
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
        form.Children.Add(payload);
        Pair(format, end);
        Pair(crc, escapes);
        Pair(trigger, delay);
        form.Children.Add(error);
        var dialog = Dialog(index < 0 ? "新建快捷指令" : "编辑快捷指令", form, "保存");
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var item = new CommandSpec(name.Text.Trim(), payload.Text,
                format.SelectedIndex == 2 ? WireFormat.Hex : WireFormat.Text, (LineEnding)end.SelectedIndex,
                format.SelectedIndex == 1 ? Charset.Gbk : Charset.Utf8, format.SelectedIndex != 2 && escapes.IsChecked == true,
                (Checksum)crc.SelectedIndex, group.Text.Trim(), trigger.Text, double.IsFinite(delay.Value) ? (int)delay.Value : 0);
            var built = item.Build();
            if (item.Trigger.Length > 0 && item.Pattern().Bytes.Length is 0 or > 1024)
            {
                error.Text = "匹配内容须为有效的 1 至 1024 字节。";
                args.Cancel = true;
                return;
            }
            if (item.Group.Length == 0 || item.Group == "全部分组" || item.Name.Length == 0 || built.Bytes.Length == 0)
            {
                error.Text = built.Error ?? "请填写有效的名称、分组和内容。";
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
            if (!SaveLibrary(copy, item.Group)) args.Cancel = true;
        };
        await dialog.ShowAsync();
    }

    private bool SaveLibrary(List<CommandSpec> copy, string? group = null)
    {
        if (_closed || _exiting) return false;
        if (copy.Count > 500 && copy.Count > _commands.Count) { Notify("指令库最多保存 500 条。"); return false; }
        try { LocalFiles.Save(_commandsFile, copy); }
        catch (Exception ex) { Notify("保存指令失败。" + ex.Message); return false; }
        foreach (var window in _windows.Members.Where(w => w._loadedLibrary && !w._closed && !w._exiting))
        {
            window._commands = copy;
            window.ReloadGroups(window == this ? group : null);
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
        if (ShowingHistory) RenderLibrary();
    }

    private bool CanSend => !_busy && !_sending && _job == null && _session != null && !_closed && !_exiting;

    private void UpdateSend()
    {
        StopFromUpdate.Visibility = StopSending.Visibility = _job != null ? Visibility.Visible : Visibility.Collapsed;
        Send.IsEnabled = _job != null || CanSend && _packet.Bytes.Length > 0;
        Batch.IsEnabled = FileSend.IsEnabled = CanSend && _answer == null;
        Answer.IsEnabled = _answer != null || CanSend && _job == null;
        Answer.Content = _answer == null ? "自动应答" : "停止应答";
        MoreLabel.Text = _answer == null ? "发送选项" : "应答已开启";
        Capture.IsEnabled = _record != null || _session != null && !_busy;
        Repeat.IsChecked = _answer != null ? false : Repeat.IsChecked;
        SaveCommand.IsEnabled = _packet.Bytes.Length > 0;
        SendLabel.Text = _job != null ? "停止" + _jobName : Repeat.IsChecked == true ? "开始定时" : "发送";
        Repeat.IsEnabled = _answer == null && _job == null;
        CheckMode.IsEnabled = Draft.IsEnabled = SendFormat.IsEnabled = Ending.IsEnabled = _job == null;
        SendCharset.IsEnabled = Escapes.IsEnabled = _job == null && _draftMode == 0;
        RepeatInterval.IsEnabled = _job == null && Repeat.IsChecked == true;
        foreach (var button in _quickSend) button.IsEnabled = CanSend;
    }

    private async Task RunJob(string name, Func<SerialSession, CancellationToken, Task> run)
    {
        if (!CanSend || _session is not { } session) return;
        using var job = new CancellationTokenSource();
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
            if (!_closed) Remember(command);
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
