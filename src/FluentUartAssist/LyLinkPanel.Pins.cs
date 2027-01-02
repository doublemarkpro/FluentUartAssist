using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    static readonly string[] PinNames = ["DIO", "CLK", "RX", "TX"];
    static readonly string[] PinModes = ["浮空输入", "上拉输入", "下拉输入", "推挽低", "推挽高", "开漏低", "开漏高"];

    sealed class PinTool(Connection? connection = null)
    {
        public readonly Connection? Device = connection;
        public readonly LyLinkPinSession Pins = new(connection == null ? null :
            new LyLinkClient(packet => connection.Hid.Exchange(packet, 2400)));
        public string Note = "";
        public string ReadAt = "";
        public int Pin;
        public readonly int[] Modes = new int[4];
        public string PulseMs = "20";
        public bool PulseHigh = true;
        public readonly string[] Frequencies = ["1000", "1000", "1000", "1000"];
        public readonly string[] Duties = ["500", "500", "500", "500"];
        public readonly int[] ServoUs = [1500, 1500, 1500, 1500];
        public readonly bool[] Servo = new bool[4];
        public LyLinkPwmSignal? Signal;
        public int MeasuredPin;
        public bool Outdated;
        public LyLinkPinReadings Readings = new();
        public readonly LyLinkServoRange[] Limits = [new(), new(), new(), new()];
    }

    PinTool gpioTool = new(), pwmTool = new();
    readonly object pinIo = new();
    volatile PinTool? pinOwner;
    bool PinsInUse => pinOwner != null;
    int PinsPage => pinOwner == pwmTool ? 16 : 15;

    void ReleasePinLock(PinTool tool)
    {
        if (tool != pinOwner) return;
        pinOwner = null;
        MainWindow.FlashLease.Release();
    }

    static void ValidatePinRoute(Connection connection)
    {
        if (LyLinkRoute.From(connection.Client.ReadWireless()) is not { CanSend: true, Mac: null })
            throw new InvalidOperationException("请先结束无线配对或连接，确认本地 LY-Link 后重试。");
    }

    // End owns a failed connection. Dispose can run concurrently with a pending command.
    void ReleasePinsAtEnd(Connection? c)
    {
        try { pinReadStop?.Cancel(); } catch (ObjectDisposedException) { }
        if (c == null) return;
        lock (pinIo)
        {
            string message = "";
            if (pinOwner is { } owner && owner.Device == c)
            {
                try
                {
                    if (owner.Pins.Claimed)
                    {
                        ValidatePinRoute(c);
                        owner.Pins.Restore();
                    }
                }
                catch (Exception) { message = "连接中断，无法确认引脚已恢复。请核对设备输出及接线。"; }
                finally { ReleasePinLock(owner); }
            }
            if (gpioTool.Device == c) gpioTool = new() { Note = message };
            if (pwmTool.Device == c) pwmTool = new() { Note = message };
        }
    }

    void SelectPinSource(int index)
    {
        if (busy || modal || PinsInUse) return;
        if (index == 1 && session == null) { Warn("请先连接本地 LY-Link。"); return; }
        Connection? c = index == 0 ? null : session;
        if (page == 15 && gpioTool.Device != c) gpioTool = new(c);
        if (page == 16 && pwmTool.Device != c) pwmTool = new(c);
        error = "";
        Render();
    }

    bool PinConflict => PortBusy || Tracing || FlashRunning || listening;
    async void ExecutePin(PinTool tool, string action, Action<LyLinkPinSession> operation,
        bool confirm = true, bool restoring = false)
    {
        if (disposed || modal || busy || (page == 15 ? gpioTool : pwmTool) != tool) return;
        var c = tool.Device;
        bool gpio = tool == gpioTool;
        if (c != null)
        {
            if (c != session || PinsInUse && tool != pinOwner) return;
            if (!restoring && PinConflict) { Warn("请先结束追踪、烧录、串口及数据监听。"); return; }
            if (!restoring && Meter?.Tripped == true) { Warn("过流保护已触发，请先排查供电。"); return; }
            if (confirm && !await Dialog("确认引脚操作", V(10, Mono(c.Hid.Serial, 14, Blue), Wrap(action, 15, Ink),
                    Wrap("DIO / CLK 与调试接口共用，RX / TX 与串口共用。确认已停止其他工具，核对接线及外部电平，避免输出冲突。"),
                    Wrap("操作后请先恢复引脚，再切换页面或断开连接。", 13, Gold)), "在调试器上执行")) return;
            if (disposed || busy || c != session || page != (gpio ? 15 : 16)) return;
        }
        error = "";
        bool sent = false;
        try
        {
            if (c == null) operation(tool.Pins);
            else
            {
                busy = true;
                hint = action + "…";
                Render();
                await polling;
                if (disposed || c != session || page != (gpio ? 15 : 16)) return;
                if (!restoring && (PinConflict || Meter?.Tripped == true))
                    throw new InvalidOperationException("设备状态已变化，请核对占用及供电。");
                if (pinOwner == null)
                {
                    if (!MainWindow.FlashLease.Wait(0))
                        throw new InvalidOperationException("其他会话正在占用设备，请先释放烧录或调试接口。");
                    pinOwner = tool;
                }
                await Task.Run(() =>
                {
                    lock (pinIo)
                    {
                        if (disposed || pinOwner != tool) return;
                        ValidatePinRoute(c);
                        sent = true;
                        operation(tool.Pins);
                    }
                });
                if (disposed || c != session) return;
            }
            tool.Outdated = false;
            tool.Note = $"{DateTime.Now:HH:mm:ss}  ·  {action}";
            if (gpio) tool.ReadAt = tool.Pins.Levels == null ? "" : DateTime.Now.ToString("HH:mm:ss");
            if (c != null) Log(gpio ? "GPIO" : "PWM", action);
        }
        catch (Exception ex)
        {
            if (disposed) return;
            error = ex.Message;
            tool.Outdated = true;
            tool.Note = "未确认  ·  " + action;
            Log(gpio ? "GPIO" : "PWM", error);
        }
        finally
        {
            if (c != null)
            {
                if (!disposed && c == session)
                {
                    if (sent && (confirm || restoring)) InvalidateDebug("引脚用途已变化，请重新识别目标");
                    lock (pinIo)
                        if (!tool.Pins.Claimed) ReleasePinLock(tool);
                }
                busy = false;
                hint = "";
            }
            if (!disposed) { StateChanged?.Invoke(); Render(); }
        }
    }

    FrameworkElement PinHeader(PinTool tool, string name)
    {
        var pins = tool.Pins;
        bool pwm = tool == pwmTool;
        var source = Segments(["离线示例", "实机"], pins.Simulated ? 0 : 1, SelectPinSource);
        source.IsHitTestVisible = !busy && !PinsInUse;
        source.Opacity = busy || PinsInUse ? .65 : 1;
        string restoreLabel = pwm ? "全部停止并恢复" : "恢复引脚";
        var restore = Allow(Btn(restoreLabel, () => ExecutePin(tool, restoreLabel, p => p.Restore(), false, true),
            "\uE777", pins.Claimed ? "red" : ""), pins.Claimed && !busy);
        var state = pins.Uncertain ? Badge("状态未知", Red, Bg, true)
            : pins.Claimed ? Badge(pins.Simulated ? "模拟中" : "占用中", Gold, Bg, true)
            : Badge(pins.Simulated ? "模拟" : "本地 USB", Blue, Soft, true);
        var heading = H(10, T(name, 18, true), state);
        FrameworkElement header = tight ? V(9, heading, Between(source, restore)) : Between(heading, H(12, source, restore));
        string note = pins.Uncertain ? "输出可能仍在继续。请恢复引脚，核对实际电平后再操作。"
            : pins.Simulated ? "示例仅在本机运行。切换数据源时将清空配置和读数。"
            : pins.Claimed ? "正在占用设备。请先恢复引脚，再切换工具或断开。"
            : "仅限本地 LY-Link。请先停止外部调试器、串口及占用引脚的其他工具。";
        var b = V(8, header, Wrap(note, 13, pins.Uncertain ? Red : pins.Claimed ? Gold : Muted));
        if (tool.Note != "") b.Children.Add(Wrap(tool.Note, 13, tool.Note.Contains("未确认") || tool.Note.Contains("中断") ? Red : Blue));
        return Panel(b, 14);
    }

    static TextBox PinEdit(string title, string value, Action<string> change)
    {
        var box = new TextBox { Header = title, Text = value, FontSize = 14, MaxLength = 12,
            InputScope = new() { Names = { new() { NameValue = Microsoft.UI.Xaml.Input.InputScopeNameValue.Number } } } };
        box.TextChanged += (_, _) => change(box.Text);
        return box;
    }

    FrameworkElement PinSplit(FrameworkElement left, FrameworkElement right) =>
        narrow ? V(12, left, right) : Cols((1.15, Anchor(left, r: 6)), (1, Anchor(right, l: 6)));

    FrameworkElement GpioPage()
    {
        var tool = gpioTool;
        var pins = tool.Pins;
        if (pinReadStop != null && (pinOwner == tool || tool.Device == null))
            return PinReadPanel(tool);
        bool can = !busy && !pins.Uncertain;
        var read = Allow(Btn("读取电平", () => ExecutePin(tool, "读取四路电平", p => p.ReadLevels(), false), "\uE72C"), can);
        var lines = V(12, Between(V(4, T("引脚状态", 16, true),
            Small(tool.Outdated || pins.Levels == null ? "等待读取" : $"上次回读  ·  {tool.ReadAt}")), H(4, read,
                Allow(Btn("连续读取", () => MonitorPins(tool), kind: "blue"), can))));
        for (int i = 0; i < 4; i++)
        {
            int k = i;
            string pin = PinNames[i];
            bool? high = !tool.Outdated && pins.Levels is byte bits ? (bits & (1 << i)) != 0 : null;
            var level = high switch
            {
                true => Live("高  1"),
                false => Badge("低  0", Blue, Soft, true),
                _ => Badge("未读", Muted, Bg, true)
            };
            string mode = tool.Outdated || pins.Uncertain ? "待核对" :
                pins.Mode(k) is { } m ? "已设  ·  " + PinModes[(int)m] : "未设置";
            var identity = Between(H(10, Sized(Mono(pin, 17, Blue), 44), level), Small(mode));
            var draft = Fill(Select($"{pin} 模式", PinModes, tool.Modes[i], value => tool.Modes[k] = value));
            var apply = Allow(Btn("应用", () =>
            {
                int set = tool.Modes[k];
                ExecutePin(tool, $"{pin}  ·  {PinModes[set]}", p => p.Configure(k, (LyLinkGpioMode)set));
            }, label: $"应用 {pin} 的模式"), can);
            lines.Children.Add(Rule());
            lines.Children.Add(V(8, identity, Between(Anchor(draft, r: 8), apply)));
        }

        var channelChoice = Fill(Select("脉冲引脚", PinNames, tool.Pin, i => tool.Pin = i));
        var polarity = Fill(Select("脉冲有效电平", ["高电平", "低电平"], tool.PulseHigh ? 0 : 1,
            i => { tool.PulseHigh = i == 0; Render(); }));
        var length = PinEdit("持续时间 / ms", tool.PulseMs, text => tool.PulseMs = text);
        var fire = Allow(Btn("发送一次", () =>
        {
            int pin = tool.Pin;
            bool high = tool.PulseHigh;
            if (!int.TryParse(tool.PulseMs, out int ms) || ms is < 1 or > 1000)
            { Warn("脉宽需为 1 到 1000 ms 的整数。"); return; }
            ExecutePin(tool, $"{PinNames[pin]}  ·  {(high ? "高" : "低")}电平脉冲  ·  {ms} ms", p => p.Pulse(pin, high, ms));
        }, "\uE768", "blue"), can);
        var pulse = Panel(V(13, Between(T("单次脉冲", 16, true), Badge("1 – 1000 ms", Blue, Soft)),
            Cols((1, Anchor(V(6, Small("引脚"), channelChoice), r: 5)), (1, Anchor(V(6, Small("极性"), polarity), l: 5))),
            PinWave(500, true, tool.PulseHigh),
            length, Between(H(5, Link("10 ms", () => length.Text = "10"), Link("100 ms", () => length.Text = "100")), fire),
            Rule(), Wrap("电平取自命令回读。短脉冲结束后，回读值可能已回到原电平。开漏高为释放状态，实际电平取决于外部电路。", 13)));
        var result = V(12, PinHeader(tool, "GPIO 控制"));
        if (tool.Readings.Total != 0) result.Children.Add(PinReadPanel(tool));
        result.Children.Add(PinSplit(Panel(lines), V(12, pulse)));
        return result;
    }
}
