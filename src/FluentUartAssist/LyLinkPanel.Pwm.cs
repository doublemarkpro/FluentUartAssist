using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    FrameworkElement PinWave(int duty, bool single = false, bool positive = true)
    {
        var canvas = new Canvas { Height = 56 };
        var high = new Line { Y1 = 9, Y2 = 9, Stroke = B(Line) };
        var low = new Line { Y1 = 47, Y2 = 47, Stroke = B(Line) };
        var wave = new Polyline { StrokeThickness = 2, Stroke = B(Blue) };
        canvas.Children.Add(high);
        canvas.Children.Add(low);
        canvas.Children.Add(wave);
        canvas.SizeChanged += (_, e) =>
        {
            double w = low.X2 = high.X2 = e.NewSize.Width;
            wave.Points.Clear();
            void At(double x, bool active) => wave.Points.Add(new Point(x * w, active == positive ? 9 : 47));
            if (single)
            {
                At(0, false); At(.25, false); At(.25, true); At(.75, true); At(.75, false); At(1, false);
            }
            else if (duty is 0 or 1000) { At(0, duty == 1000); At(1, duty == 1000); }
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    At(i / 3d, true);
                    At((i + duty / 1000d) / 3, true);
                    At((i + duty / 1000d) / 3, false);
                    At((i + 1) / 3d, false);
                }
            }
        };
        return Box(Between(canvas, Anchor(V(20, Mono("1", 12, Muted), Mono("0", 12, Muted)), l: 10)), Bg, 10);
    }

    static string PinHz(uint hz) => hz == 0 ? "频率未报告" : $"{hz:N0} Hz";

    FrameworkElement PwmPage()
    {
        var tool = pwmTool;
        var pins = tool.Pins;
        int pin = tool.Pin;
        if (pinReadStop != null && (pinOwner == tool || tool.Device == null)) return PinReadPanel(tool);
        bool can = !busy && !pins.Uncertain;
        bool servo = tool.Servo[pin];
        int running = Enumerable.Range(0, 4).Count(i => pins.Output(i) != null);
        var channels = V(11, Between(T("输出通道", 16, true), Badge(pins.Uncertain ? "状态未知" : $"{running} / 4 已启用", Blue, Soft)));
        for (int i = 0; i < 4; i++)
        {
            int index = i;
            var output = pins.Output(i);
            var choose = Btn(PinNames[i], () => { tool.Pin = index; Render(); }, kind: pin == i ? "blue" : "",
                label: $"配置 {PinNames[i]}");
            var stop = Allow(Btn("停止", () => ExecutePin(tool, $"{PinNames[index]}  ·  停止输出",
                p => p.StopPwm(index), false), kind: "flat", label: $"停止 {PinNames[i]} 输出"), can && output != null);
            var summary = pins.Uncertain ? T("待恢复", 13, true, Red) :
                output == null ? Small("未启用") : T($"{PinHz(output.ActualHz)}  ·  {output.DutyPermille / 10d:0.#}%", 13, true, Green);
            var status = output == null || pins.Uncertain ? V(1, summary) :
                V(2, summary, Small($"设定 {output.RequestedHz:N0} Hz"));
            channels.Children.Add(Cols((-1, Sized(choose, 64)), (1, Anchor(status, l: 12)), (-1, stop)));
        }
        channels.Children.Add(Rule());
        channels.Children.Add(Wrap("选择通道后编辑参数。启用后显示设备回报频率和设定占空比。停止最后一路会恢复引脚。", 13));

        var editor = V(12, Between(T($"{PinNames[pin]}  ·  参数", 16, true),
            Segments(["方波", "舵机"], servo ? 1 : 0, i => { tool.Servo[pin] = i == 1; Render(); })));
        var apply = Btn(pins.Output(pin) == null ? "启用输出" : "更新输出", () =>
        {
            if (!PwmParameters(tool, pin, out int hz, out int duty))
            { Warn("请输入整数频率 10 至 10 000 000 Hz，占空比 0 至 1000 ‰。"); return; }
            string detail = servo ? $"  ·  {duty * 20} µs" : "";
            tool.Signal = null;
            ExecutePin(tool, $"{PinNames[pin]}  ·  {hz:N0} Hz  ·  {duty / 10d:0.#}%{detail}",
                p => p.StartPwm(pin, hz, duty));
        }, "\uE768", "blue");
        var preview = V(7);
        void UpdatePreview()
        {
            preview.Children.Clear();
            bool valid = PwmParameters(tool, pin, out int hz, out int duty);
            apply.IsEnabled = valid && can;
            if (!valid)
            {
                preview.Children.Add(Wrap("请输入 10 – 10 000 000 Hz 和 0 – 1000 ‰ 的整数。", 13, Red));
                return;
            }
            double period = 1_000_000d / hz;
            preview.Children.Add(Between(Small("设定预览"), Mono($"{hz:N0} Hz   {duty / 10d:0.#}%", 14, Blue)));
            preview.Children.Add(PinWave(duty));
            preview.Children.Add(Wrap($"周期 {period:0.####} µs    ·    高电平 {period * duty / 1000:0.####} µs", 13));
        }
        if (servo)
        {
            var range = tool.Limits[pin];
            var slide = new Slider
            {
                Header = "50 Hz  ·  脉宽 / µs", Minimum = range.Low, Maximum = range.High,
                StepFrequency = 20, Value = tool.ServoUs[pin], SmallChange = 20, LargeChange = 100
            };
            slide.ValueChanged += (_, e) =>
            {
                tool.ServoUs[pin] = Math.Clamp((int)Math.Round(e.NewValue / 20) * 20, range.Low, range.High);
                UpdatePreview();
            };
            editor.Children.Add(slide);
            editor.Children.Add(Between(Link($"{range.Low} µs", () => slide.Value = range.Low),
                H(6, Link($"中位 {range.Center}", () => slide.Value = range.Center), Link($"{range.High} µs", () => slide.Value = range.High))));
            editor.Children.Add(Allow(Btn("设置行程", () => SetServoRange(tool, pin)), can && pins.Output(pin) == null));
            editor.Children.Add(Wrap("步进 20 µs。请按舵机规格核对供电、脉宽和机械行程。", 13, Gold));
        }
        else
        {
            var frequency = PinEdit("频率 / Hz", tool.Frequencies[pin], s => { tool.Frequencies[pin] = s; UpdatePreview(); });
            var duty = PinEdit("占空比 / ‰", tool.Duties[pin], s => { tool.Duties[pin] = s; UpdatePreview(); });
            var preset = Fill(Select("方波预设", ["时钟 · 1 MHz / 50%", "蜂鸣器 · 440 Hz / 50%", "指示灯 · 500 Hz / 10%", "调速信号 · 20 kHz / 25%"], -1, i =>
            {
                var value = i switch { 0 => ("1000000", "500"), 1 => ("440", "500"), 2 => ("500", "100"), _ => ("20000", "250") };
                frequency.Text = value.Item1;
                duty.Text = value.Item2;
            }));
            preset.PlaceholderText = "套用预设，仅修改输入框…";
            editor.Children.Add(preset);
            editor.Children.Add(Cols((1, Anchor(frequency, r: 5)), (1, Anchor(duty, l: 5))));
            editor.Children.Add(Between(Small("占空比"), H(5, Link("10%", () => duty.Text = "100"),
                Link("50%", () => duty.Text = "500"), Link("90%", () => duty.Text = "900"))));
        }
        UpdatePreview();
        editor.Children.Add(preview);
        editor.Children.Add(Between(Wrap("点击后应用至 " + PinNames[pin], 13), apply));
        var result = V(12, PinHeader(tool, "PWM 信号"));
        if (tool.Readings.Total != 0) result.Children.Add(PinReadPanel(tool));
        result.Children.Add(PinSplit(V(12, Panel(channels), PwmMeasurement(tool, running == 0 && can)), V(12, Panel(editor))));
        return result;
    }

    static bool PwmParameters(PinTool tool, int pin, out int hz, out int duty)
    {
        if (tool.Servo[pin])
        {
            hz = 50;
            duty = tool.Limits[pin].Duty(tool.ServoUs[pin]);
            return true;
        }
        duty = 0;
        return int.TryParse(tool.Frequencies[pin], out hz) && hz is >= 10 and <= 10_000_000
            && int.TryParse(tool.Duties[pin], out duty) && duty is >= 0 and <= 1000;
    }

    FrameworkElement PwmMeasurement(PinTool tool, bool can)
    {
        int pin = tool.Pin;
        var button = Allow(Btn("测量 " + PinNames[pin], () =>
        {
            ExecutePin(tool, $"测量 {PinNames[pin]}  ·  80 ms", p =>
            {
                tool.Signal = null;
                tool.Readings = new();
                tool.MeasuredPin = pin;
                tool.Signal = p.Measure(pin);
            });
        }, "\uE9D9"), can);
        var area = V(10, Between(T("输入测量", 16, true), H(4, button,
            Allow(Btn("连续测量", () => MonitorPins(tool), kind: "blue"), can))));
        if (!can) area.Children.Add(Wrap("请先停止全部输出并恢复引脚。", 13, Gold));
        else if (tool.Signal is not { } s || tool.MeasuredPin != pin)
            area.Children.Add(Wrap("选择上方通道，接入待测信号后单次测量。采样窗口 80 ms。", 13));
        else if (!s.HasSignal)
            area.Children.Add(T($"{PinNames[pin]}  ·  未捕获周期，电平为{(s.High ? "高" : "低")}", 14, true, Gold));
        else
        {
            area.Children.Add(Between(Mono($"{s.FrequencyHz:N1} Hz", 19, Blue), Badge($"{s.DutyPermille / 10d:0.#}%", Blue, Soft)));
            area.Children.Add(Wrap($"{PinNames[pin]}  ·  高电平 {s.HighMicroseconds:N0} µs    ·    周期 {s.PeriodMicroseconds:N0} µs", 13));
        }
        return Panel(area);
    }
}
