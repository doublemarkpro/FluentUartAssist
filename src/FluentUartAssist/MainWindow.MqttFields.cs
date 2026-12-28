using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed class MqttFieldRow(MqttJsonField node)
    {
        public MqttJsonField Field => node;
        public Thickness Indent => new(Math.Min(node.Depth, 6) * 12, 0, 0, 0);
        public string Chevron => node.Count == 0 ? "" : node.Expanded ? "\uE70D" : "\uE76C";
        public string Label => node.Name.Length == 0 ? "\"\"" : LogicText.SingleLine(node.Name);
        public string Display => node.Display;
        public string Type => node.Type;
        public string Path => node.Path;
    }

    private void ShowMqttFields(MqttJsonField? anchor = null)
    {
        if (_mqttJson == null) return;
        var rows = _mqttJson.Fields.Select(f => new MqttFieldRow(f)).ToArray();
        MqttFields.ItemsSource = rows;
        var focus = anchor == null ? rows.FirstOrDefault() : rows.FirstOrDefault(r => r.Field == anchor);
        if (focus != null) MqttFields.ScrollIntoView(focus);
    }

    private void InspectMqttField(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not MqttFieldRow row) return;
        if (row.Field.Count > 0)
        {
            row.Field.Toggle();
            ShowMqttFields(row.Field);
            return;
        }
        if (MqttFields.ContainerFromItem(row) is not FrameworkElement target) return;
        var value = new TextBlock
        {
            Text = row.Display, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas, Microsoft YaHei UI")
        };
        var flyout = new Flyout { Content = new StackPanel { MaxWidth = 360, Spacing = 8, Children =
        {
            new TextBlock { Text = row.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 },
            new ScrollViewer { MaxHeight = 200, Content = value }
        }}};
        flyout.ShowAt(target);
    }

    private void CopyMqttField(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MqttFieldRow row }) CopyValue(row.Field.Value);
    }

    private void MqttFieldContext(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MqttFieldRow row } target) return;
        e.Handled = true;
        var menu = new MenuFlyout();
        var value = new MenuFlyoutItem { Text = "复制字段值" };
        var path = new MenuFlyoutItem { Text = "复制字段路径" };
        value.Click += (_, _) => CopyValue(row.Field.Value);
        path.Click += (_, _) => CopyValue(row.Path);
        menu.Items.Add(value);
        menu.Items.Add(path);
        if (e.TryGetPosition(target, out var point)) menu.ShowAt(target, point);
        else menu.ShowAt(target);
    }
}
