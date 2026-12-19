using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void SizeLogicDrawer(object sender, SizeChangedEventArgs args)
    {
        // Keep enough room for the report columns and the waveform toolbar.
        Grid.SetColumn(LogicDrawer, args.NewSize.Width >= 900 ? 1 : 0);
    }

    private void ToggleLogicPane(object sender, RoutedEventArgs args)
    {
        CancelLogicClick();
        bool acquire = ReferenceEquals(sender, LogicAcquire) && LogicAcquire.IsChecked == true;
        LogicAcquire.IsChecked = acquire;
        SamplePane.Visibility = acquire ? Visibility.Visible : Visibility.Collapsed;
        if (acquire) PrepareSampling();
        bool decode = ReferenceEquals(sender, LogicDecode) && LogicDecode.IsChecked == true;
        bool measure = ReferenceEquals(sender, LogicMeasure) && LogicMeasure.IsChecked == true;
        LogicDecode.IsChecked = decode;
        LogicMeasure.IsChecked = measure;
        LogicPaneTitle.Text = acquire ? "采集" : decode ? "解码" : "测量";
        DecodePane.Visibility = decode ? Visibility.Visible : Visibility.Collapsed;
        MeasurePane.Visibility = measure ? Visibility.Visible : Visibility.Collapsed;
        LogicDrawer.Visibility = acquire || decode || measure ? Visibility.Visible : Visibility.Collapsed;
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
        DecoderRows.Children.Clear();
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
        LogicAcquire.IsEnabled = enabled;
        LogicDrawer.IsHitTestVisible = enabled;
        DecodePane.IsEnabled = MeasurePane.IsEnabled = enabled;
        LogicDecode.IsEnabled = LogicMeasure.IsEnabled = LogicSettings.IsEnabled =
            LogicSelect.IsEnabled = LogicAll.IsEnabled = enabled && _capture != null;
    }
}
