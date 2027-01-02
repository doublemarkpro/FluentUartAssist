using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    static string Format(double value, string unit)
    {
        if (Math.Abs(value) is > 0 and < 1 && unit != "V") return $"{value * 1000:0.##} µ{unit[1]}";
        return unit == "V" ? $"{value:0.00000} V" : $"{value:0.###} {unit}";
    }

    static Button Allow(Button button, bool enabled)
    {
        button.IsEnabled = enabled;
        if (!enabled) button.Opacity = .55;
        return button;
    }

    void Render()
    {
        if (disposed || !loadedOnce) return;
        if (PinsInUse) page = PinsPage;
        refresh.Clear();
        // A page switch during a background scan renders disabled controls.
        // Redraw them when the scan completes even if the device list is unchanged.
        shownDevices = busy ? null : devices;
        string[] labels = devices.Select((d, i) => $"{d.Port ?? "HID"}    ·    {(d.Serial.Length > 0 ? d.Serial : "探针 " + (i + 1))}").ToArray();
        var choose = Select("选择 LY-Link 探针", labels, selected, i => { if (!busy && !online) { selected = i; error = ""; Render(); } }, tight ? 186 : 233);
        choose.PlaceholderText = labels.Length == 0 ? "未发现设备" : "请选择探针";
        choose.IsEnabled = !busy && !online && labels.Length > 0;
        var connection = Allow(Btn(online ? "断开" : "连接", Connect, online ? "\uE711" : "\uE71B", online ? "" : "blue"), !busy && (online || selected >= 0));
        if (PinsInUse) connection.IsEnabled = false;
        var tools = H(7, choose);
        if (!online) tools.Children.Add(Allow(Btn("", () => Scan(), "\uE72C", "", "刷新设备列表"), !busy));
        tools.Children.Add(connection);
        var title = H(10, T("LY-Link 管理", tight ? 19 : 23, true));
        if (!tight) title.Children.Add(online ? Live("已连接") : Badge("未连接", Muted, Bg, true));
        string[] tabs = ["设备概览", "功耗分析", "无线管理", "UART / RTT", "事件日志", "调试接口", "变量追踪", "在线烧录", "MCU Flash", "离线工程", "离线烧录", "逻辑分析仪", "串口示波器",
            "I²C", "SPI", "GPIO", "PWM", "SPI Flash", "Flash 文件",
            "实时调参", "FreeRTOS", "RTOS Trace", "内存查看", "HardFault", "探针维护"];
        (string Name, int[] Pages)[] groups = [("设备管理", [0, 2, 24, 4]), ("烧录工具", [7, 8, 9, 10, 17, 18]),
            ("测量仪器", [1, 11, 12]), ("通信调试", [3, 13, 14, 15, 16]), ("MCU 调试", [5, 6, 19, 20, 21, 22, 23])];
        int group = Array.FindIndex(groups, g => g.Pages.Contains(page));
        recentTool[groups[group].Name] = page;
        title.Children.Add(ToolFinder(tabs, groups));
        var menu = Select("选择 LY-Link 工具分组", groups.Select(g => g.Name).ToArray(), group,
            i => { page = recentTool.GetValueOrDefault(groups[i].Name, groups[i].Pages[0]); nextRadio = 0; Render(); }, 123);
        var nav = H(tight ? 3 : 11);
        foreach (int i in groups[group].Pages)
        {
            int k = i;
            var tab = Btn("", () => { page = k; if (k is 2 or 3) nextRadio = 0; Render(); }, "", "flat", tabs[i]);
            if (i == page) tab.Loaded += (_, _) => tab.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            tab.Padding = new(4, 0, 4, 0); tab.Height = 32;
            tab.Content = T(tabs[i], 14, i == page, i == page ? Blue : Muted);
            nav.Children.Add(V(2, tab, new Border { Height = 3, Width = 28, CornerRadius = new(2), Background = i == page ? B(Blue) : null }));
        }
        var navScroll = new ScrollViewer { Content = nav, HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        nav.IsHitTestVisible = !PinsInUse;
        menu.IsEnabled = !PinsInUse;
        var head = V(5, Between(title, tools), Cols((-1, Anchor(menu, 0, 0, 12)), (1, navScroll), (-1, Link(tight ? "原作者" : "原作者与购买", AuthorDialog))));
        if (PinsInUse)
            head.Children.Add(Wrap("共享引脚正在使用。请先恢复引脚，再切换工具、关闭窗口或断开设备。", 13, Gold));
        if (Maintaining && page != 24)
            head.Children.Add(Between(T("正在检查探针或固件", 13, true, Blue), Link("查看维护", () => { page = 24; Render(); })));
        if (MemoryRunning && page != 22)
            head.Children.Add(Between(T("正在访问目标内存", 13, true, Blue), Link("查看内存", () => { page = 22; Render(); })));
        if (FaultBusy && page != 23)
            head.Children.Add(Between(T("正在分析异常", 13, true, Gold), Link("查看异常", () => { page = 23; Render(); })));
        if (TuneRunning && page != 19)
            head.Children.Add(Between(T("等待参数回读", 13, true, Gold), Link("查看调参", () => { page = 19; Render(); })));
        if (NorRunning && page != 17)
            head.Children.Add(Between(T("SPI Flash 操作进行中", 13, true, Blue), Link("查看进度", () => { page = 17; Render(); })));
        if (BusRunning && page != busPage)
            head.Children.Add(Between(T("外设通信进行中", 13, true, Blue), Link("查看外设", () => { page = busPage; Render(); })));
        if (LogicRunning && page != 11)
            head.Children.Add(Between(T("正在采集逻辑信号", 13, true, Blue), Link("查看采集", () => { page = 11; Render(); })));
        if (scopeRunning && page != 12)
            head.Children.Add(Between(T("串口示波器采集中", 13, true, Blue), Link("查看波形", () => { page = 12; Render(); })));
        if (McuFlashRunning && page != 8)
            head.Children.Add(Between(T("正在读取 MCU Flash", 13, true, Blue), Link("查看读取", () => { page = 8; Render(); })));
        if (OfflineDeviceBusy && page != 10)
            head.Children.Add(Between(T("正在处理离线任务", 13, true, Gold), Link("查看任务", () => { page = 10; Render(); })));
        if (FlashRunning && page != 7)
            head.Children.Add(Between(T(flashReal ? "实机任务占用调试接口，状态轮询已暂停" : "模拟烧录任务进行中", 13, true, Gold),
                Link("查看烧录", () => { page = 7; Render(); })));
        if (Tracing && page != 6)
            head.Children.Add(Between(T(simulation ? "模拟变量追踪中" : "调试接口由变量追踪占用", 13, true, Blue),
                Link("查看追踪", () => { page = 6; Render(); })));
        if (!string.IsNullOrEmpty(error))
            head.Children.Add(Box(Between(Wrap(error, 13, Red), Btn("", () => { error = ""; Render(); }, "\uE711", "flat", "关闭提示")), dark ? "402623" : "FFF0F0", 7));
        else if (hint.Length > 0) head.Children.Add(T(hint, 13, false, Muted));
        if (Meter?.Tripped == true && page != 4)
            head.Children.Add(Box(Wrap("过流保护已触发。请先检查目标板、接线和供电，再解除保护。", 13, Red), dark ? "402623" : "FFF0F0", 9));
        FrameworkElement body = page switch
        {
            19 => TunePage(), 20 => RtosPage(), 21 => RtosTracePage(),
            22 => MemoryPage(), 23 => FaultPage(), 24 => MaintenancePage(),
            13 => I2cPage(), 14 => SpiPage(), 15 => GpioPage(), 16 => PwmPage(), 17 => NorPage(), 18 => FatPage(),
            1 => PowerAnalyzerPage(), 11 => LogicPage(), 12 => ScopePage(),
            10 => OfflineDevicePage(), 9 => OfflineJobPage(), 8 => McuFlashPage(), 7 => FlashPage(),
            6 => WatchPage(), 5 => DebugPage(), 4 => Journal(),
            _ when !online => Offline(),
            0 => Overview(),
            2 => WirelessPage(),
            _ => TapPage()
        };
        var scroller = new ScrollViewer
        {
            Content = Anchor(body, 0, 0, 1, 1),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        FrameworkElement viewport = scroller;
        // Keep running state and cancellation accessible even with a long firmware list.
        if (page == 7) viewport = Rows((1, scroller), (-1, Anchor(FlashOperation(), 0, 10, 1, 1)));
        Content = Anchor(Rows((-1, Anchor(head, 0, 9, 0, 11)), (1, viewport)), 0, 0, 0, 2);
        foreach (var update in refresh) update();
    }

    FrameworkElement Offline()
    {
        var found = devices.ElementAtOrDefault(selected);
        var art = Center(Sized(LyLinkArt.Create(false, false, dark, "", ""), 284, 134));
        var name = found != null ? "LY-Link    ·    " + (found.Port ?? "Control HID") : devices.Length > 0 ? "请选择一台 LY-Link" : "等待接入 LY-Link";
        var note = found == null ? "通过 USB 接入探针，选择序列号后点击连接。" : $"序列号  {found.Serial}    ·    连接仅使用 Control HID，串口保持可用。";
        var act = found == null ? Btn("刷新设备", () => Scan(), "\uE72C") : Btn("连接 LY-Link", Connect, "\uE71B", "blue");
        var queue = new CheckBox { IsChecked = readQueue, IsEnabled = !busy, Content = "读取设备采样队列" };
        queue.Checked += (_, _) => readQueue = true;
        queue.Unchecked += (_, _) => readQueue = false;
        var card = Center(V(10, art, Center(T(name, 21, true)), Center(Wrap(note, 14)), Center(queue),
            Center(Wrap("部分固件会与其他工具共用队列。取消勾选可只轮询实时读数。", 13)), Center(Allow(act, !busy))));
        return Rows((1, Panel(card, 30)), (-1, Anchor(Authors(), 0, 12)));
    }

    FrameworkElement AuthorLinks()
    {
        var links = H(8);
        foreach (var pair in new (string label, string url)[]{
            ("官网","https://lyiot.cn/"), ("Gitee","https://gitee.com/cauzyx"),
            ("GitHub","https://github.com/lyiot"), ("淘宝购买","https://item.taobao.com/item.htm?from=detail&id=1105024154457")
        })
        {
            var b = Btn(pair.label, async () =>
            {
                try { if (!await Launcher.LaunchUriAsync(new Uri(pair.url))) Warn("无法打开链接 · " + pair.url); }
                catch (Exception e) { Warn("打开链接失败 · " + e.Message); }
            }, "\uE8A7", "link", pair.label + "  ·  " + pair.url);
            links.Children.Add(b);
        }
        return links;
    }

    FrameworkElement Authors()
    {
        var title = V(3, T("LY-Link 原作者  ·  工程师流云", 14, true), Small("硬件、固件与官方工具由原作者提供"));
        return Panel(tight ? V(6, title, AuthorLinks()) : Between(title, AuthorLinks()), 14);
    }

    async void AuthorDialog() => await Dialog("LY-Link  ·  工程师流云", V(10, Wrap("LY-Link 硬件、固件与官方工具来自原作者。以下链接通过默认浏览器打开。"), AuthorLinks()));

    async void Details()
    {
        if (session is not { } c) return;
        FrameworkElement Row(string k, string v) => Between(Small(k), T(v, 14, true));
        await Dialog("LY-Link 设备详情", Sized(V(13,
            Row("序列号", c.Hid.Serial), Row("USB 产品", c.Product), Row("VID / PID", "CAFE / 4011"),
            Row("固件版本", c.Version.Length > 0 ? c.Version : "未报告"), Row("控制接口", "Control HID"),
            Row("串口", c.Device.Port ?? "未匹配到串口"), Row("目标芯片", target.Length > 0 ? target : "未查询"),
            Row("功耗数据", last!.Source), Rule(), Wrap("识别芯片时会尝试访问 SWD。使用其他调试器时，请先结束调试。", 13)), 390));
    }

    FrameworkElement Overview()
    {
        var c = session!;
        var art = Center(Sized(LyLinkArt.Create(true, Meter!.Powered, dark, target, c.Device.Port ?? ""), tight ? 137 : narrow ? 170 : 214, tight ? 76 : 101));
        var id = Middle(V(6, H(10, T("LY-Link", 21, true), Badge("USB")), Mono("SN  " + c.Hid.Serial, 13, Muted), Small("固件  " + (string.IsNullOrEmpty(c.Version) ? "未报告" : c.Version))));
        var identify = Allow(Btn("识别芯片", Identify, "\uE721", "flat", "通过 SWD 识别目标芯片"), !busy);
        var targetInfo = Middle(V(3, Small("目标芯片"), T(target.Length == 0 ? "未查询" : target, 16, true), Left(identify)));
        var port = Middle(V(7, Small("串口通道"), T(c.Device.Port ?? "未匹配", 17, true), Small("USB CDC")));
        var actions = Middle(V(8, Allow(Btn("打开终端", () => { if (c.Device.Port is { } p) OpenTerminal?.Invoke(p); }, "\uE756", "blue"), c.Device.Port != null && OpenTerminal != null),
            Fill(Btn("设备详情", Details))));
        var hero = tight ? Rows((-1, Cols((-1, Anchor(art, 0, 0, 10)), (1, id), (-1, actions))), (-1, Anchor(Between(H(8, Small("目标芯片"), T(target.Length == 0 ? "未查询" : target, 14, true)), identify), 0, 7))) :
            Cols((-1, Anchor(art, 0, 0, 15)), (1.15, id), (-1, Anchor(VRule(), 0, 6, 16, 6)), (1, targetInfo),
                (-1, narrow ? new Grid() : Anchor(VRule(), 0, 6, 16, 6)), (narrow ? -1 : .76, narrow ? new Grid() : port), (-1, actions));
        var banner = Panel(hero, tall ? 15 : 11);
        banner.Background = new LinearGradientBrush
        {
            StartPoint = new(0, .5),
            EndPoint = new(1, .5),
            GradientStops ={
            new GradientStop{Color=C(dark?"20364C":"E4F1FF"),Offset=0},new GradientStop{Color=C(Card),Offset=.5}}
        };
        return Rows((-1, banner), (1, Anchor(MonitorView(true), 0, 12, 0, 12)), (-1, Authors()));
    }

    FrameworkElement MonitorView(bool compact)
    {
        if (Meter is not { Present: true })
            return Panel(Center(V(9, T("此探针暂未提供功耗数据", 16, true), Small("请确认硬件具有功耗传感器，并检查固件是否支持功耗查询。"))), 22);
        var trace = Graph(compact);
        var control = Controls(compact);
        return tight ? V(12, trace, control) : Cols((1, Anchor(trace, 0, 0, 12)), (-1, Sized(control, narrow ? 245 : 286)));
    }


    FrameworkElement Reading(string title, int index)
    {
        var number = Mono("—", narrow ? 18 : 23, index == channel ? Blue : Ink);
        number.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var unit = Small("");
        refresh.Add(() =>
        {
            var m = Meter!;
            string value = index switch { 0 => Format(m.Milliamps, "mA"), 1 => Format(m.Volts, "V"), _ => Format(m.Milliwatts, "mW") };
            var parts = value.Split(' ');
            number.Text = parts[0]; unit.Text = parts[1];
        });
        return V(4, Small(title), H(4, number, Anchor(unit, 0, 5)));
    }

    FrameworkElement Graph(bool compact)
    {
        var paused = history.Paused;
        var tools = H(3, Btn(paused ? "继续" : "暂停", () =>
        {
            if (!history.Paused && Points.Count == 0) return;
            history.Pause(!history.Paused); Render();
        }, paused ? "\uE768" : "\uE769", "flat", paused ? "恢复曲线更新" : "固定当前曲线，实时读数继续刷新"));
        if (compact) tools.Children.Add(Btn("展开", () => { page = 1; Render(); }, "\uE8A7", "link"));
        else tools.Children.Add(Select("曲线时间窗口", ["5 秒", "10 秒", "30 秒", "60 秒"], Array.IndexOf(new[] { 5, 10, 30, 60 }, seconds),
            i => { seconds = new[] { 5, 10, 30, 60 }[i]; Render(); }, 91));
        var header = Between(H(8, T("实时功耗", 16, true), Dot(paused ? Gold : Green, 7), Small(paused ? "曲线已暂停" : last!.Source)), tools);
        var amounts = Cols((1, Reading("电流", 0)), (-1, Anchor(VRule(), 0, 0, 10)), (1.12, Reading("电压", 1)), (-1, Anchor(VRule(), 0, 0, 10)), (1, Reading("功率", 2)));
        var chart = new LyLinkPlot { MinHeight = compact ? 145 : 205 };
        refresh.Add(() => chart.Update(Points, channel, seconds, compact, dark));
        var channels = Segments(["电流", "电压", "功率"], channel, i => { channel = i; Render(); });
        var bottom = Between(Left(channels), compact ? Small($"最近 {seconds} 秒") : Btn("导出 CSV", Export, "\uE74E"));
        var count = Small("");
        refresh.Add(() => count.Text = $"{last!.Source}   ·   {Points.Count(p => p.Seconds >= Points[^1].Seconds - seconds):N0} 点" +
            (lost == 0 ? "" : $"   ·   缺采 {lost:N0} 点"));
        var plot = Rows((-1, header), (-1, Anchor(amounts, 0, 10, 0, 9)), (1, chart), (-1, Anchor(bottom, 0, 7)), (-1, compact ? new Grid() : Anchor(count, 0, 8)));
        return Panel(plot, 14);
    }

    FrameworkElement Controls(bool compact)
    {
        var m = Meter!;
        var state = m.Tripped ? Badge("已触发", Red, dark ? "492B29" : "FDEAE9", true) :
            m.LimitMa == 0 ? Badge("保护已关闭", Red, dark ? "492B29" : "FDEAE9", true) :
            m.Powered ? Live("已供电") : Badge("关闭", Muted, Bg);
        var sw = new ToggleSwitch { OnContent = "", OffContent = "", IsOn = m.Powered, MinWidth = 0, Width = 50, IsEnabled = !busy };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sw, "目标供电");
        bool block = false;
        sw.Toggled += (_, _) =>
        {
            if (block || sw.IsOn == m.Powered) return;
            block = true; sw.IsOn = m.Powered; block = false;
            Control(m.Tripped ? LyLinkControl.Restore : m.Powered ? LyLinkControl.Off : LyLinkControl.On);
        };
        string limit = m.LimitMa is > 0 ? $"阈值 {m.LimitMa} mA" : m.LimitMa == 0 ? "保护已关闭" : "阈值未报告";
        var upper = V(tall ? 13 : 10, Between(T("电源控制", 16, true), state),
            Between(V(4, T("目标供电", 14, true), Small(m.Tripped ? "已触发过流保护" : m.Powered ? "3.3 V 输出已开启" : "输出已关闭")), sw), Rule(),
            Between(V(4, T("过流保护", 14, true), T(limit, 12, false, m.LimitMa == 0 ? Red : Muted)), Allow(Btn("调整", () => Control(LyLinkControl.Limit)), !busy && m.LimitMa != null)));
        if (m.Tripped) upper.Children.Add(Fill(Allow(Btn("解除过流保护", () => Control(LyLinkControl.Restore), "\uE7BA"), !busy)));
        var rate = Between(V(4, T("设备采样率", 14, true), Small(m.RateHz is > 0 ? m.RateHz + " Hz" : "未报告")), Allow(Btn("设置", () => Control(LyLinkControl.Rate)), !busy && m.RateHz != null));
        upper.Children.Add(rate);
        var charge = Mono("—", 14);
        var peak = Mono("—", 14);
        var average = Mono("—", 14);
        var min = Mono("—", 14);
        var max = Mono("—", 14);
        refresh.Add(() =>
        {
            charge.Text = Meter?.ChargeMah is { } q ? $"{q:0.000} mAh" : "—";
            peak.Text = Meter?.PeakMa is { } p ? Format(p, "mA") : "—";
            if (compact || Points.Count == 0) return;
            double sum = 0, hi = double.MinValue, lo = double.MaxValue;
            int n = 0;
            for (int i = Points.Count - 1; i >= 0 && Points[i].Seconds >= Points[^1].Seconds - seconds; i--)
            {
                double a = Points[i].Milliamps; hi = Math.Max(a, hi); lo = Math.Min(a, lo); sum += a; n++;
            }
            average.Text = Format(sum / n, "mA"); min.Text = Format(lo, "mA"); max.Text = Format(hi, "mA");
        });
        var summary = V(tall ? 13 : 10, Between(Small("设备峰值电流"), peak), Between(Small("累计电量"), charge));
        if (compact)
        {
            upper.Children.Add(Rule());
            upper.Children.Add(summary);
            upper.Children.Add(Fill(Btn("查看功耗详情", () => { page = 1; Render(); }, "\uE945")));
            return Panel(upper, 15);
        }
        var val = Mono("", 13);
        var load = new ProgressBar { Maximum = Math.Max(1, (int)(m.LimitMa ?? 0)), Height = 6, Foreground = B(Blue), Background = B(Line) };
        refresh.Add(() =>
        {
            double a = Math.Abs(Meter!.Milliamps);
            val.Text = m.LimitMa is > 0 ? (a * 100 / m.LimitMa.Value).ToString("0.###") + "%" : "—";
            load.Value = m.LimitMa is > 0 ? Math.Min(a, m.LimitMa.Value) : 0;
        });
        upper.Children.Add(Rule());
        upper.Children.Add(V(8, Between(Small("电流 / 保护阈值"), val), load));
        var stats = V(tall ? 13 : 9, Between(T("最近电流", 16, true), Small((history.Paused ? "已暂停 · " : "") + seconds + " 秒")),
            Between(Small("窗口平均电流"), average), Between(Small("窗口最高电流"), max), Between(Small("窗口最低电流"), min),
            Rule(), summary, Fill(Allow(Btn("清零累计电量", () => Control(LyLinkControl.ClearCharge)), !busy && m.ChargeMah != null)));
        return Rows((1, Panel(upper, 15)), (-1, Anchor(Panel(stats, 15), 0, 12)));
    }

    FrameworkElement Journal()
    {
        var v = V(0, Between(T("设备事件", 16, true), H(8, Small($"{events.Count} 条"), Btn("清空", () => { events.Clear(); Render(); }, "\uE74D"))));
        if (events.Count == 0) v.Children.Add(Anchor(Small("连接、设置变化和采样异常会记录在这里。"), 0, 14));
        foreach (var entry in events)
        {
            v.Children.Add(Anchor(Rule(), 0, 9, 0, 9));
            v.Children.Add(Cols((-1, Sized(Mono(entry.At.ToString("HH:mm:ss"), 13, Muted), 85)), (-1, Sized(Left(Badge(entry.Kind)), 78)), (1, Wrap(entry.Text, 14, Ink))));
        }
        return Panel(v, 16);
    }
}
