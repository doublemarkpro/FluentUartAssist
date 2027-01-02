using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    LyLinkBusPlan CurrentPlan(BusState state)
    {
        var plan = new LyLinkBusPlan(LyLinkBusPlan.Version, state == spiState,
            BusInteger(state.Delay, 50, 60000, "每轮间隔"), state.Steps.ToArray());
        plan.Validate(state == spiState);
        return plan;
    }

    void AddBusStep(BusState state)
    {
        if (!BusIdle) return;
        try
        {
            if (state.Steps.Count >= LyLinkBusPlan.Limit) throw new ArgumentException("每个方案最多 32 条。");
            bool spi = state == spiState;
            string name = state.StepName.Trim();
            if (name.Length == 0) name = spi ? "指令 " + (state.Steps.Count + 1) : $"{i2cAddress} / {(i2cWidth == 0 ? "直读" : i2cRegister)}";
            var item = spi
                ? new LyLinkBusStep(name, SpiCommand().Clock, "", 0, "", 0, spiTx, spiMode, spiNoCs, int.Parse(spiPad), spiDummy, state.Expected.Trim())
                : new LyLinkBusStep(name, I2cClock, i2cAddress, i2cWidth, i2cRegister,
                    BusInteger(i2cLength, 1, 256, "读取长度"), "", 0, false, 0, "", state.Expected.Trim());
            item.Build(spi);
            state.Steps.Add(item);
            state.StepName = state.Expected = error = "";
            StateChanged?.Invoke();
            Render();
        }
        catch (Exception ex) { Warn(ex.Message); }
    }

    void ExecuteBusPlan(BusState state, bool loop)
    {
        if (!BusIdle || state.Steps.Count == 0) return;
        try
        {
            var plan = CurrentPlan(state);
            RunBus(state, () => plan.Steps[0].Build(plan.Spi), loop, plan);
        }
        catch (Exception ex) { Warn(ex.Message); }
    }

    async void SaveBusPlan(BusState state)
    {
        if (!BusIdle) return;
        try
        {
            var plan = CurrentPlan(state);
            await BusSave(state, ".json", "指令方案", plan.ToJson);
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
    }

    async void LoadBusPlan(BusState state)
    {
        if (!BusIdle) return;
        var path = await BusPick(".json", "指令方案");
        if (!BusIdle || path == null) return;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 1024 * 1024) throw new InvalidDataException("请选择小于 1 MiB 的方案。");
            using var reader = new StreamReader(stream);
            var plan = LyLinkBusPlan.Parse(reader.ReadToEnd(), state == spiState);
            if (state.Steps.Count != 0 && !await Dialog("替换当前方案", Wrap($"用文件中的 {plan.Steps.Length} 条指令替换当前列表。载入后不会发送。"), "替换")) return;
            if (!BusIdle) return;
            state.Steps.Clear();
            state.Steps.AddRange(plan.Steps);
            state.Delay = plan.DelayMs.ToString();
            state.Note = $"已载入 {plan.Steps.Length} 条指令，尚未执行。";
            state.Expanded = true;
            error = "";
            StateChanged?.Invoke();
            Render();
        }
        catch (Exception ex) { if (!disposed) Warn("无法载入方案。" + ex.Message); }
    }

    void ApplyBusStep(BusState state, LyLinkBusStep item)
    {
        if (!BusIdle) return;
        state.Expected = item.Expected;
        state.StepName = item.Name;
        if (state == spiState)
        {
            UseSpiTemplate(new(item.Name, item.Tx, item.Mode, item.Clock, item.NoCs, item.Padding, item.Dummy));
            return;
        }
        i2cAddress = item.Address;
        i2cKhz = item.Clock.ToString();
        i2cWidth = item.RegisterFormat;
        i2cRegister = item.Register;
        i2cLength = item.Length.ToString();
        i2cWrite = "";
        state.ReadBack = false;
        state.Note = "已填入设置，尚未读取。";
        Render();
    }

    FrameworkElement BusPlanPanel(BusState state)
    {
        bool spi = state == spiState;
        var steps = state.Steps;
        var tools = H(4, Btn("载入方案", () => LoadBusPlan(state), kind: "flat"),
            Allow(Btn("保存方案", () => SaveBusPlan(state), kind: "flat"), BusIdle && steps.Count > 0));
        var toggle = Btn(spi ? "指令组" : "寄存器表", () => { state.Expanded = !state.Expanded; Render(); },
            state.Expanded ? "\uE70D" : "\uE76C", "flat");
        var panel = V(8, Between(H(5, toggle, Badge($"{steps.Count} / 32")), tools));
        if (!state.Expanded)
        {
            panel.Children.Add(Small(spi ? "展开以组合指令、定时执行并检查回复。" : "展开以保存常用寄存器，批量读取并比较变化。"));
            return Panel(panel, 12);
        }
        var name = BusInput("步骤名称", state.StepName, s => state.StepName = s, 40);
        name.PlaceholderText = "名称（可选）";
        var expected = BusInput("预期回复", state.Expected, s => state.Expected = s, 2048);
        expected.PlaceholderText = "预期回复 HEX（可选）";
        panel.Children.Add(BusFields((1, name), (1.5, expected), (-1, Btn(spi ? "加入当前指令" : "加入当前读操作", () => AddBusStep(state), "\uE710"))));
        panel.Children.Add(Wrap(spi ? "使用上方传输参数。每条指令单独收发，预期回复含命令阶段的字节。回复不匹配时停止。" :
            "只加入读取操作。请排除只写、读取会清空或改变状态的地址。每条可填写完整的预期回复，回复不符时停止。", 12));
        if (steps.Count > 0)
        {
            var list = V(3);
            for (int i = 0; i < steps.Count; i++)
            {
                int index = i;
                var step = steps[i];
                var cmd = step.Build(spi);
                string summary = $"{cmd.Label}  ·  {cmd.TxHex}" + (step.Expected.Length == 0 ? "" : "   预期 " + step.Expected);
                var latest = state.History.FirstOrDefault(e =>
                    (e.Source == (state.Real ? session?.Hid.Serial : "模拟")) &&
                    e.Command.Kind == cmd.Kind && e.Command.Clock == cmd.Clock &&
                    e.Command.Address == cmd.Address && e.Command.Receive == cmd.Receive &&
                    e.Command.Mode == cmd.Mode && e.Command.NoCs == cmd.NoCs && e.Command.TxHex == cmd.TxHex);
                var info = V(2, T($"{i + 1:00}   {step.Name}", 13, true), Small(summary));
                ToolTipService.SetToolTip(info, summary);
                if (latest != null)
                {
                    var prev = state.History.SkipWhile(x => x != latest).Skip(1).FirstOrDefault(x => x.Error == "" && LyLinkBusAnalysis.SameTransfer(x, latest));
                    int changes = prev == null ? 0 : prev.Rx.Zip(latest.Rx).Count(x => x.First != x.Second);
                    info.Children.Add(Mono($"{latest.Time:HH:mm:ss}   {(changes > 0 ? $"{changes} B 变化   " : "")}{(latest.Error == "" ? latest.RxHex : latest.Error)}",
                        12, latest.Error.Length > 0 ? Red : changes > 0 ? Gold : Green));
                }
                list.Children.Add(Between(info, H(3, Link("填入", () => ApplyBusStep(state, step)),
                    Allow(Btn("", () => { if (!BusIdle || index == 0) return; (steps[index - 1], steps[index]) = (steps[index], steps[index - 1]); Render(); }, "\uE74A", "flat", "上移"), index > 0),
                    Btn("", () => { if (BusIdle) { steps.RemoveAt(index); StateChanged?.Invoke(); Render(); } }, "\uE74D", "flat", "移除"))));
            }
            panel.Children.Add(Box(new ScrollViewer { Content = list, MaxHeight = 236 }, Bg, 8));
            var delay = BusInput("组间等待毫秒数", state.Delay, x => state.Delay = x, 5);
            panel.Children.Add(Between(H(7, Small("每轮间隔"), Sized(delay, 84), Small("ms")), H(6,
                Allow(Btn("执行一轮", () => ExecuteBusPlan(state, false), "\uE768", "blue"), BusAllowed(state)),
                Allow(Btn("循环执行", () => ExecuteBusPlan(state, true)), BusAllowed(state)))));
        }
        return Panel(panel, 12);
    }

    // X is the sample index. A missing reading breaks the line.
    FrameworkElement PeripheralTrend(double?[] values, string color, int height, bool level = false)
    {
        var canvas = new Canvas { Height = height };
        canvas.SizeChanged += (_, args) =>
        {
            canvas.Children.Clear();
            var valid = values.OfType<double>().ToArray();
            if (valid.Length == 0) return;
            double min = level ? 0 : valid.Min(), max = level ? 1 : valid.Max();
            double width = Math.Max(1, args.NewSize.Width - 4);
            Polyline? curve = null;
            double oldY = 0;
            for (int n = 0; n < values.Length; n++)
            {
                if (values[n] is not double value) { curve = null; continue; }
                double x = 2 + width * n / Math.Max(1, values.Length - 1);
                double y = min == max ? height / 2d : 3 + (height - 6) * (max - value) / (max - min);
                if (curve == null)
                {
                    curve = new Polyline { Stroke = B(color), StrokeThickness = 1.8 };
                    canvas.Children.Add(curve);
                    curve.Points.Add(new Point(x - 1, y));
                }
                else if (level) curve.Points.Add(new Point(x, oldY));
                curve.Points.Add(new Point(x, y));
                oldY = y;
            }
        };
        return canvas;
    }

    void BusInspect(StackPanel card, BusState state, LyLinkBusEntry item)
    {
        var data = item.Rx;
        bool spi = state == spiState;
        int index = Math.Clamp(state.ByteIndex, 0, data.Length - 1);
        int width = tight ? 8 : 12, start = index / width * width;
        var tx = item.Command.Tx;
        int addressBytes = spi && tx.Length > 0 && (tx[0] is 0x03 or 0x5a) && tx.Length - item.Command.Padding >= 4 ? 3 : 0;
        var baseline = state.Baseline;
        card.Children.Add(Rule());
        var buttons = H(4, Btn("设为基准", () => { state.Baseline = item; Render(); }, kind: "flat"),
            Allow(Btn("", () => { state.Baseline = null; Render(); }, "\uE74D", "flat", "清除基准"), baseline != null));
        card.Children.Add(Between(T(spi ? "同步收发 · 字节对照" : "寄存器数据 · 字节对照", 14, true), buttons));
        if (baseline != null)
        {
            int overlap = Math.Min(data.Length, baseline.Rx.Length);
            int changes = Enumerable.Range(0, overlap).Count(i => data[i] != baseline.Rx[i]);
            bool same = LyLinkBusAnalysis.SameTransfer(item, baseline);
            card.Children.Add(Wrap($"基准 {baseline.Time:HH:mm:ss.fff}  ·  {baseline.Source}  ·  {baseline.Command.Label}  ·  共同比较 {overlap} B，变化 {changes} B" +
                (same ? "" : "。来源或指令不同，仅按偏移对比。"), 12, same ? Muted : Gold));
        }
        var grid = new Grid { RowSpacing = 3, ColumnSpacing = 3 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(62) });
        int rows = spi ? 3 : 2;
        for (int i = 0; i < rows + (baseline != null ? 1 : 0); i++)
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Add(grid, Small("偏移"), 0);
        if (spi) Add(grid, Mono("MOSI", 13, Muted), 0, 1);
        Add(grid, Mono(spi ? "MISO" : "RX", 13, Blue), 0, rows - 1);
        if (baseline != null) Add(grid, Small("基准"), 0, rows);
        for (int col = 1; col <= width; col++)
        {
            int at = start + col - 1;
            grid.ColumnDefinitions.Add(new());
            if (at >= data.Length) continue;
            bool changed = baseline != null && at < baseline.Rx.Length && data[at] != baseline.Rx[at];
            Add(grid, Center(Mono($"+{at}", 12, Muted)), col);
            if (spi) Add(grid, Center(Mono($"{tx[at]:X2}", 14, at >= tx.Length - item.Command.Padding ? Gold :
                at == 0 ? Blue : at <= addressBytes ? Green : Muted)), col, 1);
            var b = Btn("", () => { state.ByteIndex = at; Render(); }, kind: "flat", label: $"第 {at + 1} 字节 · {data[at]:X2}");
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.Padding = new(1);
            b.Height = 26;
            b.Background = B(index == at ? "076BC2" : Bg);
            b.Content = Mono($"{data[at]:X2}", 13, at == index ? "FFFFFF" : changed ? Gold : Blue);
            Add(grid, b, col, rows - 1);
            if (baseline != null) Add(grid, Center(Mono(at < baseline.Rx.Length ? $"{baseline.Rx[at]:X2}" : "—", 13, changed ? Gold : Muted)), col, rows);
        }
        card.Children.Add(Box(grid, Bg, 8));
        var nav = H(2, Allow(Btn("", () => { state.ByteIndex = start - width; Render(); }, "\uE76B", "flat", "前一组字节"), start > 0),
            Allow(Btn("", () => { state.ByteIndex = start + width; Render(); }, "\uE76C", "flat", "后一组字节"), start + width < data.Length));
        card.Children.Add(Between(Mono($"+{index}    0x{data[index]:X2}    {data[index]}    {Convert.ToString(data[index], 2).PadLeft(8, '0')}", 14, Blue), nav));
        var bits = new Grid { ColumnSpacing = 4 };
        for (int i = 0; i < 8; i++)
        {
            int bit = 7 - i;
            bool set = (data[index] & (1 << bit)) != 0;
            bool changed = baseline != null && index < baseline.Rx.Length && ((baseline.Rx[index] ^ data[index]) & (1 << bit)) != 0;
            bits.ColumnDefinitions.Add(new());
            Add(bits, Box(Center(H(4, Small($"b{bit}"), Mono(set ? "1" : "0", 14, changed ? Gold : set ? Blue : Muted))),
                set ? Soft : Bg, 3, 4, changed ? Gold : null), i);
        }
        card.Children.Add(bits);
        var series = state.History.Where(x => LyLinkBusAnalysis.SameTransfer(x, item)).Take(120).Reverse()
            .Select(x => x.Rx.Length > index ? (double?)x.Rx[index] : null).ToArray();
        if (series.Length > 1)
        {
            card.Children.Add(Small($"相同指令 · 第 {index + 1} 字节  ·  最近 {series.Length} 次  ·  {series.Min():0} – {series.Max():0}"));
            card.Children.Add(PeripheralTrend(series, Blue, 42));
        }
        card.Children.Add(Wrap($"完整回复校验    CRC-8/SMBUS  {LyLinkBusAnalysis.Crc8(data):X2}    ·    CRC-16/MODBUS  {LyLinkBusAnalysis.Crc16(data):X4}" +
            (spi ? "    ·    发送首字节为蓝色，追加填充为金色" + (addressBytes == 3 ? "，绿色为常见 Flash 读指令的地址位置" : "") : ""), 12));
        if (data.Length > 1)
        {
            byte crc = LyLinkBusAnalysis.Crc8(data.AsSpan(0, data.Length - 1));
            ushort crc16 = data.Length >= 3 ? LyLinkBusAnalysis.Crc16(data.AsSpan(0, data.Length - 2)) : (ushort)0;
            if (crc == data[^1] || data.Length >= 3 && (data[^2] | (data[^1] << 8)) == crc16)
                card.Children.Add(Wrap("按回复数据试算，" + (crc == data[^1] ? "末字节与 CRC-8 一致。" : "") +
                    (data.Length >= 3 && (data[^2] | (data[^1] << 8)) == crc16 ? "末两字节与低位在前的 CRC-16 一致。" : "") +
                    "具体校验范围请查阅器件说明。", 12, Green));
        }
    }
}
