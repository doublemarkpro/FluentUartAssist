using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private void EditLogicDecoder() => EditLogicDecoder(LogicMode);

    private async void EditLogicDecoder(LogicKind kind)
    {
        if (!LogicIdle) return;
        var group = logicPlan.Buses.Where(b => b.Kind == kind).ToArray();
        var bus = group[0];
        var stack = V(11);
        ComboBox Pin(string title, int value, bool optional = false)
        {
            string[] pins = Enumerable.Range(0, 4).Select(LogicPinLabel).ToArray();
            return Select(title, optional ? ["未接入", .. pins] : pins, value + (optional ? 1 : 0), _ => { }, 175);
        }
        StackPanel Field(string title, FrameworkElement edit) => V(4, Small(title), edit);
        var a = Pin("主通道", bus.A);
        bool uart = bus.Kind is LogicKind.Uart or LogicKind.Modbus;
        bool spi = bus.Kind == LogicKind.Spi;
        var b = Pin("数据通道", uart ? group.ElementAtOrDefault(1)?.A ?? -1 : bus.B, uart || spi);
        var c = Pin("MISO", bus.C, true);
        var cs = Pin("CS", bus.Select, true);
        var mode = Select("时钟模式", ["0  ·  0 / 0", "1  ·  0 / 1", "2  ·  1 / 0", "3  ·  1 / 1"], bus.Mode, _ => { }, 175);
        var baud = Sized(LogicNumber("波特率", bus.Baud), 175);
        var bits = Select("数据位", ["7", "8"], bus.Bits - 7, _ => { }, 175);
        var parity = Select("校验", ["无", "偶校验", "奇校验"], bus.Parity, _ => { }, 175);
        var stops = Select("停止位", ["1", "2"], bus.Stops - 1, _ => { }, 175);
        var invert = new CheckBox { Content = spi ? "高电平片选" : "反相电平", IsChecked = bus.Invert };
        var reverse = new CheckBox { Content = spi ? "低位先行" : "高位先行", IsChecked = bus.Reverse };
        if (uart)
        {
            stack.Children.Add(H(12, Field("RX", a), Field("TX（可选）", b)));
            stack.Children.Add(H(12, baud, Field("数据位", bits)));
            stack.Children.Add(H(12, Field("校验", parity), Field("停止位", stops)));
            stack.Children.Add(Wrap("每位至少需要 2 个样点，建议使用 4 个以上。", 13));
        }
        else if (spi)
        {
            stack.Children.Add(H(12, Field("CLK", a), Field("MOSI", b)));
            stack.Children.Add(H(12, Field("MISO", c), Field("CS", cs)));
            stack.Children.Add(H(12, Field("模式 · CPOL / CPHA", mode), Small("8 位数据")));
        }
        else
        {
            stack.Children.Add(H(12, Field("SCL", a), Field("SDA", b)));
            stack.Children.Add(Wrap("按 7 位地址解析，帧表显示读写方向与应答状态。", 13));
        }
        if (uart || spi) stack.Children.Add(H(12, invert, reverse));
        if (!await Dialog(LogicModes[(int)bus.Kind] + " 解码设置", Sized(stack, 365), "应用")) return;
        int first = a.SelectedIndex, other = b.SelectedIndex - (uart || spi ? 1 : 0);
        LogicPlan plan;
        if (uart)
        {
            if (!int.TryParse(baud.Text, out int value) || value <= 0 || other == first)
            { Warn("请使用正整数波特率，RX 与 TX 不能指向同一通道。"); return; }
            var rx = new LogicBus(kind, first, Baud: value, Bits: bits.SelectedIndex + 7,
                Parity: parity.SelectedIndex, Stops: stops.SelectedIndex + 1,
                Invert: invert.IsChecked == true, Reverse: reverse.IsChecked == true);
            plan = new(other < 0 ? [rx] : [rx, rx with { A = other }], Tx: other, Rx: first);
        }
        else
        {
            var decoded = spi ? new LogicBus(LogicKind.Spi, first, other, c.SelectedIndex - 1, cs.SelectedIndex - 1,
                Mode: mode.SelectedIndex, Invert: invert.IsChecked == true, Reverse: reverse.IsChecked == true)
                : new LogicBus(LogicKind.I2c, first, other);
            if (decoded.Pins.Distinct().Count() != decoded.Pins.Length || decoded.B < 0 && decoded.C < 0)
            { Warn("同一总线不能重复使用通道，并且至少要接入一根数据线。"); return; }
            plan = new([decoded]);
        }
        var combined = logicPlan.Buses.Select(b => b.Kind).Distinct().SelectMany(k =>
            k == kind ? plan.Buses : logicPlan.Buses.Where(b => b.Kind == k)).ToArray();
        RecodeLogic(LyLinkLogic.Combine(combined));
    }
}
