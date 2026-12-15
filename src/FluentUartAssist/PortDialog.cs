using System.IO.Ports;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed class PortDialog : ContentDialog
{
    private readonly PortOptions _original;
    private readonly ComboBox _bits, _parity, _stop, _flow;
    private static readonly StopBits[] Stops = [StopBits.One, StopBits.OnePointFive, StopBits.Two];

    public PortDialog(PortOptions options, FrameworkElement root)
    {
        _original = options;
        XamlRoot = root.XamlRoot;
        RequestedTheme = root.ActualTheme;
        Title = "串口参数";
        PrimaryButtonText = "应用";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Primary;
        var form = new Grid { ColumnSpacing = 16, RowSpacing = 16, Margin = new Thickness(0, 8, 0, 8) };
        form.ColumnDefinitions.Add(new ColumnDefinition());
        form.ColumnDefinitions.Add(new ColumnDefinition());
        form.RowDefinitions.Add(new RowDefinition());
        form.RowDefinitions.Add(new RowDefinition());

        ComboBox Field(int row, int column, string name, string[] choices, int selected)
        {
            var box = new ComboBox { Header = name, ItemsSource = choices, SelectedIndex = selected,
                MinWidth = 145, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, name);
            Grid.SetColumn(box, column);
            Grid.SetRow(box, row);
            form.Children.Add(box);
            return box;
        }
        _bits = Field(0, 0, "数据位", ["5", "6", "7", "8"], options.DataBits - 5);
        _parity = Field(0, 1, "校验位", ["无 (N)", "奇校验 (O)", "偶校验 (E)", "标记 (M)", "空格 (S)"], (int)options.Parity);
        _stop = Field(1, 0, "停止位", ["1", "1.5", "2"], Array.IndexOf(Stops, options.StopBits));
        _flow = Field(1, 1, "流控制", ["无", "XON/XOFF", "RTS/CTS", "RTS + XON/XOFF"], (int)options.Handshake);
        Content = form;
    }

    public PortOptions Result => _original with
    {
        DataBits = _bits.SelectedIndex + 5,
        Parity = (Parity)_parity.SelectedIndex,
        StopBits = Stops[_stop.SelectedIndex],
        Handshake = (Handshake)_flow.SelectedIndex
    };
}
