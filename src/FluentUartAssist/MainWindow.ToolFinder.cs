using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private string Keywords(ToolTarget target)
    {
        if (target.Pane != null)
            return "串口工具 " + (target.Pane switch
            {
                ToolPane.Library => "指令库 收藏 commands",
                ToolPane.History => "历史 发送记录 history",
                ToolPane.Check => "CRC XOR checksum",
                ToolPane.Ascii => "字符编码",
                ToolPane.Batch => "循环 batch",
                ToolPane.Answer => "匹配 回复 reply",
                _ => "报文生成器 RTU TCP"
            });

        var page = target.Page;
        if (page == SerialWorkspace) return "串口工具 串口收发 UART COM serial terminal";
        if (page == PlotLayout) return "串口工具 波形 趋势 plot chart";
        if (page == BusLayout) return "主站 从站 轮询 监视 寄存器 RTU TCP poll slave";
        if (page == WireLayout) return "自定义 protocol";
        if (page == NetLayout) return "TCP UDP MQTT network";
        if (page == BluetoothLayout) return "BLE Bluetooth GATT Notify Indicate 低功耗 服务 特征";
        if (page == DataLayout) return "生成 解析 模板 定长 扩展 二进制 文件头 DAT BIN CSV TXT";
        if (page == JointLayout) return "联动 工程 日志 记录 回放 时间轴 对时 fblog fbproj replay";
        if (page == LogicLayout) return "DSL DSLogic UART SPI I2C 采集 解码 logic";
        if (page == PowerLayout) return "Keysight N6705 dlog power";
        if (page == LyLinkLayout) return "LYLink LY Link LYIOT CMSIS-DAP HID 调试器 设备管理 功耗监控 电压 电流 功率 过流保护 power";
        if (page == GerberLayout) return "Altium Designer SchDoc PcbDoc 原理图 元件 位号 PCB 电路板 光绘 图层 钻孔 线宽 测量 Gerber 查看器 RS-274X Excellon ZIP gbr drl";
        if (page == FlashLayout) return "MSP430 STM32 C2000 J-Link ST-Link DSP flash";
        return page == SettingsLayout ? "主题 外观 配置 settings" : "版本 升级 update";
    }

    private void FinderOpened(object sender, object args)
    {
        if (ToolQuery.Text.Length == 0) RefreshTools();
        else ToolQuery.Text = "";
        ToolQuery.Focus(FocusState.Programmatic);
    }

    private void FilterTools(object sender, TextChangedEventArgs args) => RefreshTools();

    private void RefreshTools()
    {
        var terms = ToolQuery.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ToolResults.Items.Clear();
        // Put the serial shortcuts first when searching from the terminal, including unpinned tools.
        var serial = _order.Append(ToolPane.Modbus).Select(DefinePane).Prepend(_targets[PlotLayout]);
        var pages = _targets.Values.Where(t => t.Pane == null && t.Page != PlotLayout);
        var all = InMain(SerialWorkspace) ? serial.Concat(pages) : pages.Concat(serial);
        foreach (var target in all.OrderByDescending(t => t.Title.Equals(ToolQuery.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            string keywords = target.Title + " " + Keywords(target);
            if (terms.Any(t => !keywords.Contains(t, StringComparison.OrdinalIgnoreCase))) continue;
            bool separate = _floating.ContainsKey(target.Page) || (target.Page == NetLayout && _networkWindow != null);
            var row = new Grid { Tag = target, Width = 264, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } } };
            var label = new TextBlock { Text = target.Title };
            string group = target.Pane != null || target.Page == PlotLayout ? "串口工具" : "主窗口";
            var hint = new TextBlock
            {
                Text = separate ? "独立窗口" : group,
                Style = (Style)Root.Resources["Caption"]
            };
            Grid.SetColumn(hint, 1);
            row.Children.Add(label);
            row.Children.Add(hint);
            ToolResults.Items.Add(row);
        }
        NoTools.Visibility = ShowFlash(ToolResults.Items.Count == 0);
        if (ToolResults.Items.Count > 0)
        {
            ToolResults.SelectedIndex = 0;
            ToolResults.ScrollIntoView(ToolResults.SelectedItem);
        }
    }

    private void FinderKeyDown(object sender, KeyRoutedEventArgs args)
    {
        int count = ToolResults.Items.Count;
        if (count == 0) return;
        if (args.Key is VirtualKey.Up or VirtualKey.Down)
        {
            int step = args.Key == VirtualKey.Up ? -1 : 1;
            ToolResults.SelectedIndex = (ToolResults.SelectedIndex + step + count) % count;
            ToolResults.ScrollIntoView(ToolResults.SelectedItem);
        }
        else if (args.Key == VirtualKey.Enter) LaunchResult(ToolResults.SelectedItem);
        else return;
        args.Handled = true;
    }

    private void PickTool(object sender, ItemClickEventArgs args) => LaunchResult(args.ClickedItem);

    private void LaunchResult(object item)
    {
        if (item is not Grid { Tag: ToolTarget target }) return;
        bool detach = IsDown(VirtualKey.Control);
        ToolFinder.Hide();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _exiting) return;
            if (detach) FloatTool(target, null);
            else if (target.Page == SerialWorkspace) ShowSerial(false);
            else target.Show();
        });
    }
}
