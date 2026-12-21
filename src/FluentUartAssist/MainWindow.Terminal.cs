using FluentUartAssist.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private TerminalStyle _style = new();
    private bool _rendering, _selectedText;
    private int _documentRevision;
    private List<int> _hits = [];
    private int _hit = -1;
    private bool HoldingSelection => _selectedText;

    private void ApplyFont()
    {
        var family = new FontFamily($"{_style.Latin}, {_style.Chinese}");
        Records.FontFamily = Draft.FontFamily = family;
        Records.FontSize = Draft.FontSize = _style.Size;
        ResizeInput();
    }

    private int _inputLines = 1;
    private bool _draftExpanded;

    private bool _focusLog;
    private void FocusLogClicked(object sender, RoutedEventArgs args)
    {
        _focusLog = !_focusLog;
        UpdateHeader();
    }

    private void ResizeInput()
    {
        bool expanded = _draftExpanded;
        // Let TextBox measure actual wrapped lines, including mixed CJK and Latin fonts.
        double single = Math.Max(36, _style.Size * 1.5 + 14);
        Draft.MinHeight = single;
        Draft.MaxHeight = expanded ? 184 : Math.Min(136, single + 3 * _style.Size * 1.55);
        Draft.Height = expanded ? Draft.MaxHeight : double.NaN;
        ExpandIcon.Glyph = expanded ? "\uE70D" : "\uE70E";
    }

    private void ExpandInput(object sender, RoutedEventArgs args)
    {
        _draftExpanded = !_draftExpanded;
        ResizeInput();
        Draft.Focus(FocusState.Programmatic);
    }

    private void ArrangeLogTools(object sender, SizeChangedEventArgs args)
    {
        // Use the terminal's width, which also changes when the tools pane is resized.
        double width = args.NewSize.Width;
        bool tight = width < 630;
        LogTools.Spacing = width < 570 ? 0 : width < 650 ? 1 : 3;
        ReceiveCharset.Width = tight ? 86 : 94;
        foreach (var child in LogTools.Children)
        {
            if (child is Control button) button.Width = tight ? 28 : 32;
            if (child is Border divider) divider.Margin = new Thickness(tight ? 2 : 6, 0, tight ? 2 : 6, 0);
        }
    }

    private void ArrangeSendBar()
    {
        bool compact = DraftRow.ActualWidth < 640;
        SendBasics.Spacing = compact ? 4 : 6;
        SendFormat.Width = compact ? 73 : 85;
        SendCharset.Width = compact ? 88 : 91;
        Ending.Width = compact ? 84 : 98;
        DraftClear.Width = SaveCommand.Width = ExpandDraft.Width = compact ? 28 : 32;
        Preview.MaxWidth = compact ? 104 : 210;
    }

    private void RepeatIntervalChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_ready) ShowSendOptions();
    }

    private void ShowSendOptions()
    {
        var active = new List<string>(3);
        if (_draftMode == 0 && Escapes.IsChecked == true) active.Add("转义");
        if (CheckMode.SelectedIndex > 0)
            active.Add(CheckMode.SelectedIndex == (int)Checksum.Modbus ? "CRC16" : ((ComboBoxItem)CheckMode.SelectedItem).Content.ToString()!);
        if (Repeat.IsChecked == true)
            active.Add(double.IsFinite(RepeatInterval.Value) ? $"{(int)RepeatInterval.Value}ms" : "缺少间隔");
        string summary = string.Join(" · ", active);
        if (OptionSummary.Text == summary) return;
        OptionSummary.Text = summary;
        OptionSummary.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string hint = active.Count > 0 ? $"发送设置，已启用 {summary}" : "转义、校验和定时发送";
        ToolTipService.SetToolTip(SendOptions, hint);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SendOptions, hint);
    }

    private void DirectionChanged(object sender, SelectionChangedEventArgs args) { if (_ready) Reformat(); }

    private void LogSelectionChanged(object sender, RoutedEventArgs args)
    {
        if (!_ready || _rendering || _closed) return;
        bool selected = Records.Document.Selection.Length != 0;
        if (selected == _selectedText) return;
        _selectedText = selected;
        if (!selected) ScrollToLatest();
        RenderStatus();
    }

    private void RenderLog(LogChange change, bool reset = false, bool updateSearch = true)
    {
        if (!reset && change.Removed == 0 && !change.Added.Any(f => f.Text.Length > 0)) return;
        _documentRevision++;
        var doc = Records.Document;
        int start = doc.Selection.StartPosition, end = doc.Selection.EndPosition;
        bool preserve = !reset && end > start;
        _rendering = true;
        // WinUI enforces read-only for programmatic edits too. Render synchronously on the UI thread.
        Records.IsReadOnly = false;
        doc.BatchDisplayUpdates();
        try
        {
            if (!reset && change.Removed > 0)
                doc.GetRange(0, change.Removed).Text = "";

            int added = change.Added.Sum(part => part.Text.Length);
            if (added > 0)
            {
                static uint Rgb(Brush brush)
                {
                    var color = ((SolidColorBrush)brush).Color;
                    return (uint)(color.R << 16 | color.G << 8 | color.B);
                }
                uint muted = Root.ActualTheme == ElementTheme.Dark ? 0xAEB1B9U : 0x656A75U;
                string rtf = TerminalRtf.Build(change.Added, _vm.Style, Rgb(Records.Foreground), muted,
                    Rgb(RxMark.Foreground), Rgb(TxMark.Foreground));
                int offset = _vm.ScreenLength - added;
                if (reset) doc.SetText(TextSetOptions.FormatRtf, rtf);
                else doc.GetRange(offset, offset).SetText(TextSetOptions.FormatRtf, rtf);
            }
            else if (reset) doc.SetText(TextSetOptions.None, "");
            if (reset) doc.Selection.SetRange(0, 0);
            else if (preserve)
            {
                // Do not extend a selection ending at the previous tail into newly arrived bytes.
                int first = Math.Max(0, start - change.Removed);
                int last = Math.Max(0, end - change.Removed);
                if (doc.Selection.StartPosition != first || doc.Selection.EndPosition != last)
                    doc.Selection.SetRange(first, last);
            }
        }
        finally
        {
            doc.ApplyDisplayUpdates();
            Records.IsReadOnly = true;
            _selectedText = doc.Selection.Length != 0;
            _rendering = false;
        }
        if (_ready && updateSearch && SearchBar.Visibility == Visibility.Visible) Search(keepPosition: !reset);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void LogKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.End && IsDown(VirtualKey.Control)) JumpToLatest(sender, args);
        else if (args.Key == VirtualKey.Escape) Records.Document.Selection.SetRange(_vm.ScreenLength, _vm.ScreenLength);
        else if (IsDown(VirtualKey.Control) && args.Key == VirtualKey.A)
        {
            ExpandLogHistory();
            Records.Document.Selection.SetRange(0, _vm.Length);
        }
        else if (IsDown(VirtualKey.Control) && args.Key == VirtualKey.Home)
        {
            ReviewHistory();
            if (_vm.ScreenOffset > 0) ShowHistoryAt(0, PointOptions.Start);
            Records.Document.Selection.SetRange(0, 0);
            Records.Document.Selection.ScrollIntoView(PointOptions.Start);
        }
        else if (IsDown(VirtualKey.Control) && args.Key == VirtualKey.C) CopyLogText(allowAll: false);
        else return;
        args.Handled = true;
    }

    private void TerminalShortcuts(object sender, KeyRoutedEventArgs args)
    {
        if (HandleMarkerUndo(sender, args)) { args.Handled = true; return; }
        if (args.Key == VirtualKey.Escape && _editingRail && ReferenceEquals(sender, Root))
        {
            FinishRailEdit(false);
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Escape && _networkDrag != null)
        {
            CancelNetworkDrag();
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Escape && _reorder != null)
        {
            EndReorder(false);
            args.Handled = true;
            return;
        }
        if (IsDown(VirtualKey.Control) && args.Key == VirtualKey.K && ReferenceEquals(sender, Root))
        {
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) ToolFinder.ShowAt(_editingRail ? SortPages : FindToolButton);
            return;
        }
        if (IsDown(VirtualKey.Control) && args.Key == VirtualKey.Tab)
        {
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) CycleSession(IsDown(VirtualKey.Shift));
            return;
        }
        if (TerminalLayout.Visibility != Visibility.Visible || TerminalLayout.XamlRoot != ((UIElement)sender).XamlRoot) return;
        if (args.Key == VirtualKey.F11)
        {
            if (!args.KeyStatus.WasKeyDown)
            {
                FocusLogClicked(sender, args);
            }
        }
        else if (args.Key == VirtualKey.F && IsDown(VirtualKey.Control)) OpenSearch(sender, args);
        else if (args.Key == VirtualKey.F3)
        {
            if (SearchBar.Visibility != Visibility.Visible) OpenSearch(sender, args);
            else MoveMatch(IsDown(VirtualKey.Shift) ? -1 : 1);
        }
        else if (args.Key == VirtualKey.Escape && SearchBar.Visibility == Visibility.Visible) CloseSearch(sender, args);
        else return;
        args.Handled = true;
    }

    private void OpenSearch(object sender, RoutedEventArgs args)
    {
        string selected = Records.Document.Selection.Text;
        SearchBar.Visibility = Visibility.Visible;
        if (!string.IsNullOrEmpty(selected) && selected.Length <= 100 && !selected.Contains('\r')) Query.Text = selected;
        Query.Focus(FocusState.Programmatic);
        Query.SelectAll();
        Search();
    }

    private void CloseSearch(object sender, RoutedEventArgs args)
    {
        SearchBar.Visibility = Visibility.Collapsed;
        _hits.Clear();
        Records.Document.Selection.SetRange(_vm.ScreenLength, _vm.ScreenLength);
        if (Following) ShowLatestWindow();
        Records.Focus(FocusState.Programmatic);
        ScrollToLatest();
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) { if (_ready) Search(); }
    private void MatchCaseChanged(object sender, RoutedEventArgs args) => Search();
    private void PreviousMatch(object sender, RoutedEventArgs args) => MoveMatch(-1);
    private void NextMatch(object sender, RoutedEventArgs args) => MoveMatch(1);

    private void SearchKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        MoveMatch(IsDown(VirtualKey.Shift) ? -1 : 1);
    }

    private void Search(bool keepPosition = false, int preferredHit = 0)
    {
        _hits = Query.Text.Length > 0 ? TerminalText.Matches(_vm.Text, Query.Text, CaseMatch.IsChecked == true) : [];
        if (keepPosition)
        {
            _hit = _selectedText ? _hits.BinarySearch(_vm.ScreenOffset + Records.Document.Selection.StartPosition) : -1;
            if (_hit < 0) _hit = -1;
            HitCount.Text = Query.Text.Length == 0 ? "" : _hits.Count == 0 ? "无匹配" :
                _hit < 0 ? $"{_hits.Count} 处" : $"{_hit + 1} / {_hits.Count}";
            return;
        }
        _hit = -1;
        if (_hits.Count > 0) MoveMatch(1 + Math.Clamp(preferredHit, 0, _hits.Count - 1));
        else
        {
            HitCount.Text = Query.Text.Length > 0 ? "无匹配" : "";
            if (_selectedText) Records.Document.Selection.SetRange(_vm.ScreenLength, _vm.ScreenLength);
        }
    }

    private void MoveMatch(int step)
    {
        if (_hits.Count == 0) return;
        _hit = (_hit + step + _hits.Count) % _hits.Count;
        int start = _hits[_hit];
        if (start < _vm.ScreenOffset || start + Query.Text.Length > _vm.ScreenOffset + _vm.ScreenLength)
            RenderLog(_vm.WindowAround(start, Query.Text.Length), true, updateSearch: false);
        start -= _vm.ScreenOffset;
        var selection = Records.Document.Selection;
        selection.SetRange(start, start + Query.Text.Length);
        selection.ScrollIntoView(PointOptions.Start);
        HitCount.Text = $"{_hit + 1} / {_hits.Count}";
    }

    private async void ChooseFont(object sender, RoutedEventArgs args)
    {
        ComboBox List(string title, string current, string[] families, string fallback)
        {
            var box = new ComboBox { Header = title, Width = 198, IsTextSearchEnabled = true,
                ItemsSource = families, SelectedItem = current };
            if (box.SelectedIndex < 0) box.SelectedItem = fallback;
            return box;
        }
        var latin = List("英文与数字", _style.Latin, SystemFonts.Names, "Consolas");
        var chinese = List("中文", _style.Chinese, SystemFonts.Chinese, "Microsoft YaHei UI");
        var size = new NumberBox { Header = "字号", Minimum = 10, Maximum = 30, Width = 122, Value = _style.Size,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12) };
        var raw = new CheckBox { Content = @"显示控制符（\r、\n、\t）", IsChecked = _style.Escaped };
        var labels = new CheckBox { Content = "显示收发标记和时间戳栏", IsChecked = _style.Labels };
        var defaults = new Button { Content = "恢复默认", VerticalAlignment = VerticalAlignment.Bottom };
        var panel = new StackPanel { Spacing = 10, Width = 408, Children =
        {
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { latin, chinese } },
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { size, defaults } },
            new Border { Background = Records.Background, CornerRadius = new CornerRadius(5), Child = preview },
            labels, raw,
            new TextBlock { Text = "字体用于日志与发送框。默认将 CR、LF 和 CRLF 显示为换行。", TextWrapping = TextWrapping.Wrap, FontSize = 12 }
        }};
        void PreviewStyle()
        {
            preview.Inlines.Clear();
            preview.FontSize = double.IsFinite(size.Value) ? Math.Clamp(size.Value, 10, 30) : 14;
            preview.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "RX  0123456789   AaBb\r", FontFamily = new FontFamily(latin.SelectedItem as string ?? "Consolas") });
            preview.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "串口调试  温度正常", FontFamily = new FontFamily(chinese.SelectedItem as string ?? "Microsoft YaHei UI") });
        }
        latin.SelectionChanged += (_, _) => PreviewStyle();
        chinese.SelectionChanged += (_, _) => PreviewStyle();
        size.ValueChanged += (_, _) => PreviewStyle();
        defaults.Click += (_, _) =>
        {
            var style = new TerminalStyle();
            latin.SelectedItem = style.Latin;
            chinese.SelectedItem = style.Chinese;
            size.Value = style.Size;
            raw.IsChecked = false;
            labels.IsChecked = true;
        };
        PreviewStyle();
        if (await Dialog("字体与显示", panel, "应用").ShowAsync() != ContentDialogResult.Primary) return;
        _style = new TerminalStyle(latin.SelectedItem as string ?? _style.Latin, chinese.SelectedItem as string ?? _style.Chinese,
            double.IsFinite(size.Value) ? (int)Math.Round(size.Value) : 14, raw.IsChecked == true, labels.IsChecked == true, _style.Layout, _style.FullDate).Validated();
        ApplyFont();
        Reformat();
        SavePreferences();
    }
}
