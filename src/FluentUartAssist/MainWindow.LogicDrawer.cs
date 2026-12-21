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
        LogicHeading.Visibility = ShowFlash(!_floating.ContainsKey(LogicLayout) && width >= 625);
        LogicHeading.Text = width < 740 ? "逻辑" : "逻辑分析仪";
        LogicLink.Visibility = ShowFlash(width >= 810);
        LogicFile.Visibility = ShowFlash(width >= 900);
        foreach (var button in LogicToolbar.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ButtonBase>())
        {
            button.Padding = new Thickness(width < 560 ? 8 : 11, 5, width < 560 ? 8 : 11, 6);
            if (button.Content is StackPanel panel)
                panel.Children[0].Visibility = ShowFlash(width >= 740);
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
        LogicPaneTitle.Text = acquire ? "采集模式" : trigger ? "触发" : decode ? "解码" : "测量";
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

    private void RefreshDecoderRows()
    {
        if (_logic == null || DecodePane.Visibility != Visibility.Visible) return;
        DecodeNow.Content = _logic.Pending ? "立即解析" : "重新解析";
        DecoderRows.Children.Clear();
        foreach (var shortcut in DecoderShortcuts.Children.OfType<Button>())
        {
            bool needsPair = shortcut.Tag is "Spi" or "I2c";
            shortcut.IsEnabled = _logic.Plan.Buses.Length < 64 && (!needsPair || _capture?.Channels.Length >= 2);
        }
        foreach (var bus in _logic.Plan.Buses)
        {
            var label = new TextBlock { Text = bus.Label, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            var link = new Button
            {
                Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(9, 7, 9, 7),
                Tag = DecoderRows.Children.Count
            };
            ToolTipService.SetToolTip(link, "编辑此解码器");
            link.Click += ConfigureLogic;
            DecoderRows.Children.Add(link);
        }
    }

    private void SetLogicToolsEnabled(bool enabled)
    {
        LogicAcquire.IsEnabled = LogicTrigger.IsEnabled = LogicProject.IsEnabled = enabled;
        SampleStart.IsEnabled = SampleNow.IsEnabled = enabled &&
            (_samplePins.Count == 0 || _samplePins.Any(p => p.Use.IsChecked == true));
        LogicDrawer.IsHitTestVisible = enabled;
        DecodePane.IsEnabled = MeasurePane.IsEnabled = enabled;
        LogicDecode.IsEnabled = LogicMeasure.IsEnabled = LogicSettings.IsEnabled =
            LogicSelect.IsEnabled = LogicAll.IsEnabled = enabled && _capture != null;
    }
}
