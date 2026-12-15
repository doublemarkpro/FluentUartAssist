using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private async void AdvancedBus()
    {
        if (BusSource.SelectedIndex == 0)
        {
            Notify("扩展功能需要连接设备。可在「从站模拟」启动 TCP 监听并点击「主站联调」。", InfoBarSeverity.Informational);
            return;
        }
        byte[] codes = [43, 22, 23, 8, 17];
        var group = SelectedGroup.Group;
        var unit = InputBox("站号", group.Unit);
        var function = OptionsBox("功能", ["2B / 0E  设备识别", "16  掩码写保持寄存器", "17  写入并回读", "08  串口回送测试", "11  串口服务器 ID"], 0);
        var address = InputBox("对象 ID", 0);
        var values = InputBox("参数", "", 2048);
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var dialog = Dialog("扩展功能与设备识别", new ScrollViewer { Content = new StackPanel { Width = 410, Spacing = 10,
            Children = { function, FormLine(unit, address), values, preview } } }, "读取");
        ModbusRequest? cmd = null;
        void Preview()
        {
            if (function.SelectedIndex < 0) return;
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                cmd = new(BusMode, codes[function.SelectedIndex], unit.Text, address.Text, values.Text);
                if (BusMode != ModbusMode.Tcp && PollGroup.Parse(unit.Text, "站号") == 0) throw new ArgumentException("请指定单个站号。");
                preview.Text = (BusMode == ModbusMode.Tcp ? "预览（事务号为示例）\n" : "预览\n") + Packet.FormatHex(cmd.Build());
                dialog.PrimaryButtonText = cmd.Write ? "核对写入" : "读取";
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (ArgumentException ex) { preview.Text = ex.Message; }
        }
        void Select()
        {
            int index = function.SelectedIndex;
            if (index < 0) return;
            address.Header = index switch { 0 => "起始对象 ID", 2 => "读取地址", _ => "零基地址" };
            address.Text = index is 1 or 2 ? group.Address.ToString() : "0";
            address.Visibility = index < 3 ? Visibility.Visible : Visibility.Collapsed;
            values.Visibility = index != 4 ? Visibility.Visible : Visibility.Collapsed;
            values.Header = new[] { "识别类型（1 基本 / 2 常规 / 3 扩展 / 4 单项）", "AND 掩码、OR 掩码（空格分隔）",
                "读数量、写地址、写入值（空格分隔）", "子功能 0000 · 回送值", "" }[index];
            values.Text = index switch { 0 => "1", 1 => "0xFFFF 0x0000", 3 => "0xA55A", _ => "" };
            Preview();
        }
        function.SelectionChanged += (_, _) => Select();
        foreach (var box in new[] { address, unit, values }) box.TextChanged += (_, _) => Preview();
        Select();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || cmd == null) return;
        if (cmd.Write) await ConfirmWrite(cmd, function.SelectedItem!.ToString()!);
        else StartBus(false, cmd);
    }
}
