using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void SizeLogicDrawer(object sender, SizeChangedEventArgs args)
    {
        SizeLogicToolbar();
    }

    private void SizeLogicToolbar()
    {
        double width = LogicLayout.ActualWidth;
        LogicDrawer.Width = Math.Min(_drawerWidth, Math.Max(300, width - 38));
        bool empty = _capture == null && _sampleStop == null;
        Grid.SetColumn(LogicDrawer, width >= LogicDrawer.Width + 580 || (empty && width >= 540) ? 1 : 0);
        bool stack = width < 800;
        LogicLayout.RowDefinitions[0].Height = new GridLength(stack ? 86 : 52);
        Grid.SetRow(QuickSampling, stack ? 1 : 0);
        Grid.SetColumn(QuickSampling, stack ? 0 : 1);
        Grid.SetColumnSpan(QuickSampling, stack ? 5 : 1);
        QuickSampling.Margin = new Thickness(0, 0, 0, stack ? 4 : 0);
        bool compact = width is >= 950 and < 1050;
        QuickMode.Width = compact ? 90 : 98;
        QuickRate.Width = compact ? 100 : 108;
        LogicToolbar.Spacing = compact ? 4 : 5;
        LogicHeading.Visibility = ShowFlash(!_floating.ContainsKey(LogicLayout) && (stack ? width >= 530 : width >= 950));
        LogicHeading.Text = width < 580 ? "逻辑" : "逻辑分析仪";
        LogicLink.Visibility = ShowFlash(stack ? width >= 610 : width >= 860);
        LogicFile.Visibility = ShowFlash(_sampleStop == null && width >= 1240);
        foreach (var button in LogicToolbar.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ButtonBase>())
        {
            int pad = compact ? 5 : width < 560 || !stack && width < 1080 ? 8 : 11;
            button.Padding = new Thickness(pad, 5, pad, 6);
            if (button.Content is StackPanel panel)
            {
                panel.Spacing = compact ? 4 : 6;
                panel.Children[0].Visibility = ShowFlash(width >= 950);
            }
        }
    }

    private void ShowAcquisition()
    {
        LogicAcquire.IsChecked = true;
        ToggleLogicPane(LogicAcquire, new());
    }

    private void ToggleLogicPane(object sender, RoutedEventArgs args)
    {
        if (WaveExpand.IsChecked == true && sender is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)
        {
            _restorePane = null;
            SetWaveExpanded(false);
        }
        CancelLogicClick();
        bool acquire = ReferenceEquals(sender, LogicAcquire) && LogicAcquire.IsChecked == true;
        LogicAcquire.IsChecked = acquire;
        SamplePane.Visibility = acquire ? Visibility.Visible : Visibility.Collapsed;
        bool trigger = ReferenceEquals(sender, LogicTrigger) && LogicTrigger.IsChecked == true;
        LogicTrigger.IsChecked = trigger;
        TriggerPane.Visibility = ShowFlash(trigger);
        if (acquire || trigger) PrepareSampling();
        bool decode = ReferenceEquals(sender, LogicDecode) && LogicDecode.IsChecked == true;
        bool measure = ReferenceEquals(sender, LogicMeasure) && LogicMeasure.IsChecked == true;
        LogicDecode.IsChecked = decode;
        LogicMeasure.IsChecked = measure;
        LogicPaneTitle.Text = acquire ? "采集选项" : trigger ? "触发" : decode ? "解码" : "测量";
        DecodePane.Visibility = decode ? Visibility.Visible : Visibility.Collapsed;
        MeasurePane.Visibility = measure ? Visibility.Visible : Visibility.Collapsed;
        LogicDrawer.Visibility = acquire || trigger || decode || measure ? Visibility.Visible : Visibility.Collapsed;
        if (decode) RefreshDecoderRows();
        if (measure) BuildMeasureRows();
    }

    private void CloseLogicOverlay()
    {
        if (LogicDrawer.Visibility == Visibility.Visible && Grid.GetColumn(LogicDrawer) == 0)
            ToggleLogicPane(this, new());
    }

    private void OpenDecoders(object sender, RoutedEventArgs args)
    {
        if (_series != null && _logic is { Pending: false, Plan.Buses.Length: > 0 } &&
            CurrentView != new LogicViewport(_rangeStart, _rangeEnd)) LogicDecode.IsChecked = true;
        ToggleLogicPane(sender, args);
        if (_packetReport == null && LogicDecode.IsChecked == true && _logic is { Plan.Buses.Length: > 0 } && (_logic.Pending || _series != null))
            RunCurrentDecoder(sender, args);
    }

    private void RefreshDecoderRows()
    {
        if (_logic == null) return;
        bool configured = _logic.Plan.Buses.Length > 0;
        bool uart = _logic.Plan.Buses.Any(b => b.Kind == LogicKind.Uart);
        LogicPacketExtract.IsEnabled = uart;
        LogicPacketHint.Text = !uart ? "添加 UART 解码器后可按协议提取。" :
            (_profileIndex == 2 ? "使用本地协议包" : "使用本会话的「协议解析」规则") +
            "。框选帧头即可，未选区间时提取当前视窗。";
        DecoderHint.Visibility = ShowFlash(!configured);
        DecodeNow.Visibility = ShowFlash(configured);
        LogicSelect.IsEnabled = configured && _logicJob == null;
        DecoderRows.Children.Clear();
        if (DecodePane.Visibility != Visibility.Visible) return;
        DecodeNow.Content = _series != null ? "解码当前视窗" : _logic.Pending ? "立即解析" : "重新解析";
        DecoderHint.Text = _series != null ? "选择上方总线添加解码器，应用后解析当前视窗。"
            : "选择上方总线添加解码器，应用后显示报文和详情。";
        foreach (var shortcut in DecoderShortcuts.Children.OfType<Button>())
        {
            bool needsPair = shortcut.Tag is "Spi" or "I2c";
            shortcut.IsEnabled = _logic.Plan.Buses.Length < 64 && (!needsPair || _capture?.Channels.Length >= 2);
        }
        foreach (var bus in _logic.Plan.Buses)
        {
            bool trial = _capture != null && bus.IsTrial(_capture.Rate);
            var label = new TextBlock { Text = bus.Label + (trial ? "\n低采样试解 · 可能误码" : ""),
                FontSize = 12, TextWrapping = TextWrapping.Wrap };
            var link = new Button
            {
                Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(9, 7, 9, 7),
                Tag = DecoderRows.Children.Count
            };
            ToolTipService.SetToolTip(link, trial ? LogicSerialRate.Guidance(_capture!.Rate, bus.Baud, bus.A) : "编辑此解码器");
            link.Click += ConfigureLogic;
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 }, Tag = link.Tag,
                Style = (Style)Root.Resources["LogTool"]
            };
            ToolTipService.SetToolTip(remove, "删除解码器");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "删除 " + bus.Label);
            remove.Click += RemoveDecoder;
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(remove, 1);
            row.Children.Add(link);
            row.Children.Add(remove);
            DecoderRows.Children.Add(row);
        }
    }

    private async void RemoveDecoder(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || _logic is not { } report || sender is not Button { Tag: int index } ||
            (uint)index >= report.Plan.Buses.Length) return;
        var reduced = report.WithoutDecoder(index);
        await LogicWork("更新解码器", async token =>
        {
            var remaining = report.Pending || reduced.Plan.Buses.Length == 0
                ? reduced : await DecodeWave(reduced, token);
            token.ThrowIfCancellationRequested();
            if (remaining.Plan.Protocol == null && remaining.Field == null) _profileIndex = 0;
            _logicAuto = false;
            SetLogicReport(remaining);
            RememberDecoders(remaining);
            if (remaining.Failure != null) Notify(remaining.EmptyReason!, InfoBarSeverity.Warning);
        });
    }

    private async void ShowLogicQuality(object sender, RoutedEventArgs args)
    {
        if (_listed.Length == 0 || AnalysisBusy) return;
        var rows = _listed;
        var panel = new StackPanel { Spacing = 12, MaxWidth = 430, Margin = new Thickness(0, 0, 16, 0) };
        void Text(string text, bool heading = false)
        {
            var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                FontSize = heading ? 15 : 13, IsTextSelectionEnabled = true };
            if (heading) label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            panel.Children.Add(label);
        }
        Text("按当前选区和筛选结果统计。正常率仅反映已解出报文的状态，不能用于估算丢帧率。");
        foreach (var item in LogicQuality.Summarize(rows))
        {
            panel.Children.Add(new Border { Height = 1, Background = LogicBrush(0), Opacity = .22 });
            Text($"{item.Source}   ·   {item.Frames:N0} 帧   ·   正常 {item.PassRate:0.##}%", true);
            Text($"异常 {item.BadFrames:N0} 帧   ·   共 {item.Symbols:N0} 字节   ·   字节错误 {item.BadSymbols:N0}" +
                (item.Nacks == 0 ? "" : $"   ·   NACK {item.Nacks:N0}"));
            if (item.Issues.Length > 0) Text(string.Join("   ·   ", item.Issues.Select(i => $"{i.Key} {i.Value:N0}")));
        }
        try
        {
            var dialog = Dialog("解码质量", new ScrollViewer { Content = panel, MaxHeight = Math.Max(160, LogicLayout.ActualHeight - 245) },
                rows.Any(r => r.Status != "正常") ? "只看异常" : "", LogicLayout);
            dialog.CloseButtonText = "关闭";
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed && _listed == rows)
            {
                LogicErrors.IsChecked = true;
                ListLogic(true);
                CloseLogicOverlay();
            }
        }
        catch (Exception ex) { if (!_closed) Notify(ex.Message); }
    }

    private void SetLogicToolsEnabled(bool enabled)
    {
        LogicAcquire.IsEnabled = LogicProject.IsEnabled = enabled;
        LogicTrigger.IsEnabled = enabled && !_timing.Streaming;
        QuickMode.IsEnabled = QuickRate.IsEnabled = QuickDuration.IsEnabled = enabled;
        SampleStart.IsEnabled = SampleNow.IsEnabled = enabled &&
            (_samplePins.Count == 0 || _samplePins.Any(p => p.Use.IsChecked == true));
        LogicDrawer.IsHitTestVisible = enabled;
        DecodePane.IsEnabled = MeasurePane.IsEnabled = enabled;
        LogicDecode.IsEnabled = LogicMeasure.IsEnabled = LogicSettings.IsEnabled =
            LogicAll.IsEnabled = enabled && _capture != null;
        LogicSelect.IsEnabled = enabled && _logic is { Plan.Buses.Length: > 0 };
    }
}
