using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private string? _multipleTopics;
    private string SubscriptionText => _multipleTopics ?? NetSub.Text;

    private async void EditMqttSubscriptions(object sender, RoutedEventArgs args)
    {
        if (_networkDialog != null || _closed || _exiting) return;
        bool connected = _netCancel != null;
        var editor = new TextBox
        {
            // A single-line TextBox silently discards everything after the first newline.
            AcceptsReturn = true, Text = SubscriptionText, Height = 176, IsReadOnly = connected,
            PlaceholderText = "device/yhdebug\r\ndevice/+/status\r\nstation/#",
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas, Microsoft YaHei UI"),
            VerticalContentAlignment = VerticalAlignment.Top, TextWrapping = TextWrapping.NoWrap
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editor, "订阅主题，每行一个");
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        var panel = new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = connected ? "当前连接的订阅列表。断开连接后可编辑。" :
                "每行一个主题。+ 匹配一级，# 匹配后续各级。空行和重复项会自动忽略。", TextWrapping = TextWrapping.Wrap },
            editor, note
        }};
        var dialog = _networkDialog = Dialog("MQTT 订阅主题", panel, connected ? "" : "应用", NetworkBody);
        if (connected) dialog.CloseButtonText = "关闭";
        string[] topics = [];
        void Validate()
        {
            try
            {
                topics = MqttSubscriptions.Parse(editor.Text);
                note.Text = topics.Length == 0 ? "未订阅主题，仅发布消息。" : $"共 {topics.Length} 条订阅";
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (ArgumentException ex)
            {
                note.Text = ex.Message;
                dialog.IsPrimaryButtonEnabled = false;
            }
        }
        editor.TextChanged += (_, _) => Validate();
        Validate();
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || connected || _netCancel != null) return;
            _multipleTopics = topics.Length > 1 ? string.Join("\r\n", topics) : null;
            NetSub.IsReadOnly = _multipleTopics != null;
            NetSub.Text = topics.FirstOrDefault() ?? "";
            MqttTopicCount.Text = _multipleTopics == null ? "多主题" : $"共 {topics.Length} 条";
            ToolTipService.SetToolTip(MqttSubscriptionsButton, _multipleTopics ?? "查看或编辑多个订阅主题，每行一个");
        }
        finally { _networkDialog = null; }
    }
}
