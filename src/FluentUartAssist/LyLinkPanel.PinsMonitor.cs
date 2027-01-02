using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    CancellationTokenSource? pinReadStop;

    async void MonitorPins(PinTool tool)
    {
        bool gpio = tool == gpioTool;
        int selectedPin = tool.Pin;
        int pageId = gpio ? 15 : 16;
        if (disposed || busy || modal || page != pageId || pinReadStop != null || tool.Pins.Uncertain) return;
        var c = tool.Device;
        if (c != null)
        {
            if (session != c || PinConflict || Meter?.Tripped == true || (pinOwner != null && pinOwner != tool))
            { Warn("请先检查设备、电源和引脚是否空闲。"); return; }
            if (!gpio && !await Dialog("连续测量 PWM 输入", V(8, Mono(c.Hid.Serial), T(PinNames[selectedPin], 15, true),
                Wrap("每次测量持续 80 ms，期间占用引脚。请核对电平与接线，并先关闭其他调试器。"), Wrap("点击停止后等待当前测量和引脚恢复完成。", 13, Gold)), "开始测量")) return;
            if (disposed || busy || page != pageId || c != session || PinConflict || tool.Pin != selectedPin) return;
            if (pinOwner == null)
            {
                if (!MainWindow.FlashLease.Wait(0)) { Warn("其他工具正在使用引脚。"); return; }
                pinOwner = tool;
            }
        }
        using var stop = new CancellationTokenSource();
        pinReadStop = stop;
        busy = true;
        tool.Readings = new();
        tool.MeasuredPin = selectedPin;
        tool.Signal = null;
        tool.Note = error = "";
        try
        {
            Render();
            await polling;
            if (disposed || c != null && c != session) return;
            if (!gpio && c != null) InvalidateDebug("已切换引脚用途，请重新识别开发板。");
            while (!disposed && page == pageId && !stop.IsCancellationRequested)
            {
                if (c != null && (c != session || PinConflict)) throw new IOException("连接已变化或引脚被占用。");
                var reading = await Task.Run(() =>
                {
                    lock (pinIo)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        if (disposed || c != null && pinOwner != tool) throw new IOException("原连接已结束。");
                        if (c != null)
                        {
                            ValidatePinRoute(c);
                            if (c.HasMeter && c.Client.ReadMeter().Tripped)
                                throw new InvalidOperationException("过流保护已触发，请检查供电。");
                        }
                        stop.Token.ThrowIfCancellationRequested();
                        if (gpio) tool.Pins.ReadLevels();
                        var signal = gpio ? null : tool.Pins.Measure(selectedPin);
                        return new LyLinkPinReading(DateTimeOffset.Now, gpio ? tool.Pins.Levels : null, signal);
                    }
                }, stop.Token);
                if (disposed || c != null && session != c) break;
                tool.Outdated = false;
                tool.Signal = reading.Signal;
                tool.ReadAt = reading.At.ToString("HH:mm:ss.fff");
                tool.Readings.Add(reading);
                if (page == pageId) foreach (var update in refresh) update();
                await Task.Delay(200, stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            tool.Outdated = true;
            tool.Signal = null;
            if (!disposed)
            {
                error = "连续读取已中断。历史读数不再代表当前状态。" + ex.Message;
                Log(gpio ? "GPIO" : "PWM", error);
            }
        }
        finally
        {
            if (c != null)
            {
                lock (pinIo) if (!tool.Pins.Claimed) ReleasePinLock(tool);
                nextMeter = nextRadio = 0;
            }
            busy = false;
            pinReadStop = null;
            if (!disposed)
            {
                tool.Note = $"已停止 · {tool.Readings.Total:N0} 次，图中保留最近 {tool.Readings.Points.Count} 次。";
                StateChanged?.Invoke();
                Render();
            }
        }
    }

    FrameworkElement PinReadPanel(PinTool tool)
    {
        bool gpio = tool == gpioTool;
        bool live = pinReadStop != null;
        var rows = V(8);
        var text = Small("");
        var header = Between(H(6, T(gpio ? "四路电平变化" : $"{PinNames[tool.MeasuredPin]}  ·  连续测量", 16, true),
                Badge((tool.Device == null ? "模拟" : "实机") + (live ? " · 读取中" : " · 历史"), live ? Blue : Muted, Bg)),
            live ? Btn("停止读取", () => pinReadStop?.Cancel(), "\uE71A", "red") :
            Allow(Link("清除曲线", () => { tool.Readings = new(); Render(); }), !busy));
        void Update()
        {
            var samples = tool.Readings;
            var lastSample = samples.Points.LastOrDefault();
            text.Text = lastSample == null ? "等待读数…" :
                $"{lastSample.At:HH:mm:ss.fff}    ·    累计 {samples.Total:N0} 次   ·   显示最近 {samples.Points.Count} 次";
            rows.Children.Clear();
            if (lastSample == null) return;
            if (gpio)
            {
                for (int i = 0; i < 4; i++)
                {
                    var levels = samples.Values(i);
                    bool high = levels[^1] == 1;
                    string label = samples.LastChange(i) is { } at ? $"变化 {at:HH:mm:ss.fff}" : "窗口内无变化";
                    rows.Children.Add(BusFields((-1, Sized(Mono(PinNames[i], 14), 36)),
                        (-1, Sized(Badge(high ? "高 1" : "低 0", high ? Green : Blue, Bg), 58)),
                        (1, PeripheralTrend(levels, high ? Green : Blue, 28, true)), (-1, Sized(Small(label), 126))));
                }
            }
            else
            {
                var hz = samples.Values(tool.MeasuredPin);
                var valid = hz.OfType<double>().ToArray();
                if (lastSample.Signal is { HasSignal: true } value)
                    rows.Children.Add(Between(Mono($"{value.FrequencyHz:N1} Hz   ·   {value.DutyPermille / 10d:0.#} %", 16, Blue),
                        Small($"高电平 {value.HighMicroseconds:N0} µs")));
                else rows.Children.Add(Wrap($"80 ms 内未捕获完整周期，当前电平为{(lastSample.Signal!.High ? "高" : "低")}。请检查输入或信号是否过慢。", 13, Gold));
                if (valid.Length > 0)
                {
                    rows.Children.Add(PeripheralTrend(hz, Blue, 54));
                    rows.Children.Add(Wrap($"频率 {valid.Min():N1} – {valid.Max():N1} Hz   ·   平均 {valid.Average():N1} Hz   ·   峰峰差 {valid.Max() - valid.Min():N1} Hz   ·   无周期 {hz.Length - valid.Length} 次", 13));
                }
            }
        }
        if (live) refresh.Add(Update); else Update();
        return Panel(V(8, header, text, rows, Wrap("横轴按读取顺序排列。两次读取间隔至少 200 ms，间隔内的短变化可能遗漏。", 12)), 13);
    }

    async void SetServoRange(PinTool tool, int pin)
    {
        if (disposed || modal || busy || tool.Pins.Output(pin) != null) return;
        var current = tool.Limits[pin];
        var low = PinEdit("最小脉宽 / µs", current.Low.ToString(), _ => { });
        var high = PinEdit("最大脉宽 / µs", current.High.ToString(), _ => { });
        if (!await Dialog("设置 " + PinNames[pin] + " 舵机行程", Sized(V(9, BusFields((1, low), (1, high)),
            Wrap("默认 1000–2000 µs。支持 500–2500 µs，步进 20 µs。仅调整预览范围，确认后回到中位。", 13),
            Wrap("超出舵机规格可能损坏机构，请先核对机械限位。", 14, Gold)), 370), "确认范围")) return;
        if (disposed || busy || tool != pwmTool || tool.Pin != pin) return;
        if (!int.TryParse(low.Text, out int a) || !int.TryParse(high.Text, out int b))
        { Warn("请输入整数脉宽。"); return; }
        var next = new LyLinkServoRange(a, b);
        try { next.Duty(a); }
        catch (ArgumentException ex) { Warn(ex.Message); return; }
        tool.Limits[pin] = next;
        tool.ServoUs[pin] = next.Center;
        Render();
    }
}
