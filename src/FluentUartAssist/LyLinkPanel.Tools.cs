using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    readonly Dictionary<string, int> recentTool = [];
    static readonly string[] ToolAliases =
    [
        "探针 连接 供电", "电流 电压 功率 能量 游标", "配对 蓝牙", "串口 旁路 监听",
        "历史 日志", "SWD CMSIS DAP 识别", "ELF 数组 结构体 监控", "在线烧写 编程 BIN HEX", "内部 备份 CRC 比较",
        "模板 序列号 SN 算法 工程", "部署 任务 执行 生产计数", "数字波形 协议解码 逻分", "触发 多通道 曲线",
        "I2C 总线 寄存器 扫描", "指令 片选", "电平 输入 输出 脉冲", "舵机 频率 占空比",
        "NOR W25Q 外部 存储 编程 擦除", "FAT 镜像 文件浏览", "LY1 参数 滑块", "RTOS 任务 线程 栈",
        "调度 甘特图", "SRAM HEX 搜索 读写", "异常 故障 堆栈 源码", "固件 升级 恢复 ROM 探针"
    ];

    Button ToolFinder(string[] names, (string Name, int[] Pages)[] groups)
    {
        var menu = new Flyout();
        var button = Btn(tight ? "" : "全部工具", () => { }, "\uE721", "flat", "查找 LY-Link 工具");
        button.IsEnabled = !PinsInUse;
        button.Flyout = menu;
        menu.Opening += (_, _) =>
        {
            var search = new TextBox { PlaceholderText = "输入名称或关键词，如 I2C、波形、固件…", MaxLength = 50 };
            AutomationProperties.SetName(search, "搜索工具");
            var rows = V(7);
            int first = -1;
            void Go(int id)
            {
                menu.Hide();
                if (disposed || PinsInUse || modal || id < 0) return;
                page = id; nextRadio = 0; Render();
            }
            void Filter()
            {
                first = -1; rows.Children.Clear();
                string text = search.Text.Trim();
                foreach (var group in groups)
                {
                    var found = group.Pages.Where(id => (names[id] + " " + group.Name + " " + ToolAliases[id])
                        .Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (found.Length == 0) continue;
                    if (first < 0) first = found[0];
                    rows.Children.Add(T(group.Name, 12, true, Muted));
                    foreach (var line in found.Chunk(3))
                    {
                        var panel = H(4);
                        foreach (int id in line)
                        {
                            var item = Btn(names[id], () => Go(id), "", page == id ? "blue" : "flat");
                            item.Width = 119; item.Padding = new(4, 0, 4, 0);
                            ToolTipService.SetToolTip(item, ToolAliases[id]);
                            panel.Children.Add(item);
                        }
                        rows.Children.Add(panel);
                    }
                }
                if (first < 0) rows.Children.Add(Wrap("没有匹配的工具，试试缩短关键词。"));
            }
            search.TextChanged += (_, _) => Filter();
            search.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter || first < 0) return;
                e.Handled = true;
                Go(first);
            };
            search.Loaded += (_, _) => search.Focus(FocusState.Programmatic);
            Filter();
            menu.Content = Sized(V(10, search, new ScrollViewer { Content = rows,
                MaxHeight = Math.Clamp(ActualHeight - 170, 160, 550) }), 380);
        };
        return button;
    }
}
