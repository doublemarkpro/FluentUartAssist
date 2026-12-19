using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private async void ChooseLogicChannels(object sender, RoutedEventArgs args)
    {
        if (_capture is not { } cap) return;
        var box = new StackPanel();
        var checks = cap.Channels.Select(c => new CheckBox { Content = $"{c.Label}    ·    {c.Edges.Length:N0} 次跳变", IsChecked = _visiblePins.Contains(c.Id) }).ToArray();
        foreach (var check in checks) box.Children.Add(check);
        var dlg = Dialog("显示通道", new ScrollViewer { MaxHeight = 360, Content = box }, "应用");
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || _closed) return;
        if (!checks.Any(c => c.IsChecked == true)) { Notify("至少显示一个通道。"); return; }
        _visiblePins.Clear();
        for (int i = 0; i < checks.Length; i++) if (checks[i].IsChecked == true) _visiblePins.Add(cap.Channels[i].Id);
        ScheduleLogicDraw();
    }

    private FrameSpec SessionProtocol()
    {
        if (_offline != null) return _wireSpec;
        if (!File.Exists(WirePath)) return new();
        var spec = JsonSerializer.Deserialize<FrameSpec>(File.ReadAllBytes(WirePath)) ?? throw new InvalidDataException("当前会话的协议配置无效。");
        spec.Validate();
        return spec;
    }

    private async void ConfigureLogic(object sender, RoutedEventArgs args)
    {
        if (_capture is not { } cap || _logic == null || _logicJob != null) return;
        try
        {
            var plan = _logic.Plan;
            var pins = cap.Channels;
            int Pin(ComboBox box) => box.SelectedIndex <= 0 ? -1 : pins[box.SelectedIndex - 1].Id;
            int Index(int id) => Array.FindIndex(pins, p => p.Id == id) + 1;
            ComboBox Line(string label, int id = -1) => OptionsBox(label, ["无", .. pins.Select(c => c.Label)], Index(id));
            var mode = OptionsBox("解码方式", ["使用采集文件中的全部解码器", "UART", "SPI", "I²C", "Modbus RTU"],
                _logicAuto ? 0 : (int)plan.Buses[0].Kind + 1);
            var auto = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Text = cap.Buses.Length == 0 ?
                "文件没有可识别的解码配置，请手动指定总线。" : string.Join("\n", cap.Buses.Select(b => b.Label)) };
            ComboBox a = Line("信号"), b = Line("信号"), c = Line("MISO"), cs = Line("CS");
            var baud = InputBox("波特率", 115200);
            var parity = OptionsBox("校验", ["无", "偶", "奇"], 0);
            var bits = OptionsBox("数据位", ["7", "8"], 1);
            var stops = OptionsBox("停止位", ["1", "2"], 0);
            var invert = new CheckBox { Content = "反相", MinWidth = 0 };
            var reverse = new CheckBox { Content = "高位先发", MinWidth = 0 };
            var reject = new CheckBox { Content = "过滤起始毛刺", MinWidth = 0 };
            ToolTipService.SetToolTip(reject, "忽略空闲高电平不足 0.35 位的起始沿，保留原始波形");
            var lineBreak = new CheckBox { Content = "按 LF 分行", IsChecked = plan.SplitLines, MinWidth = 0 };
            var gap = InputBox("分帧空闲 (字符)", plan.GapChars);
            var spi = OptionsBox("SPI 模式 · 8 位", ["0 · CPOL 0 / CPHA 0", "1 · CPOL 0 / CPHA 1", "2 · CPOL 1 / CPHA 0", "3 · CPOL 1 / CPHA 1"], 0);
            var tx = Line("请求通道", plan.Tx);
            var rx = Line("应答通道", plan.Rx);
            var timeout = InputBox("超时 (ms)", plan.TimeoutMs);
            var typeOptions = new[] { ValueTypeCode.UInt8, ValueTypeCode.Int8, ValueTypeCode.UInt16, ValueTypeCode.Int16, ValueTypeCode.UInt32, ValueTypeCode.Int32, ValueTypeCode.Float32, ValueTypeCode.Float64, ValueTypeCode.UInt64, ValueTypeCode.Int64 };
            var field = _logic.Field ?? new PayloadField();
            var type = OptionsBox("数据类型", typeOptions.Select(x => x.ToString()).ToArray(), Array.IndexOf(typeOptions, field.Type));
            var order = OptionsBox("字节序", PayloadField.Orders(field.Size), Math.Max(0, Array.IndexOf(PayloadField.Orders(field.Size), field.Layout)));
            type.SelectionChanged += (_, _) =>
            {
                if (type.SelectedIndex < 0) return;
                order.ItemsSource = PayloadField.Orders((field with { Type = typeOptions[type.SelectedIndex] }).Size);
                order.SelectedIndex = 0;
            };
            var offset = InputBox("偏移 (从 0 开始)", field.ByteOffset);
            var scale = InputBox("倍率", field.Scale, 18);
            var profile = OptionsBox("自定义解析", ["仅总线解码", "使用本会话「协议解析」规则", "打开本地 .fuaprotocol…", "自定义字段"],
                _profileIndex);
            var keep = new CheckBox { Content = "继续使用已打开的本地协议包", IsChecked = _importedLogic != null };
            var manual = FormLine(a, b);
            var extra = FormLine(c, cs);
            var serial = FormLine(baud, bits, parity, stops);
            serial.ColumnDefinitions[0].Width = new GridLength(1.6, GridUnitType.Star);
            var options = FormLine(invert, reverse, reject);
            var split = FormLine(gap, lineBreak);
            var response = FormLine(tx, rx, timeout);
            var fields = FormLine(type, order);
            var values = FormLine(offset, scale);
            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .8 };
            var validation = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            var stack = new StackPanel { Spacing = 8, Children = { mode, auto, manual, extra, spi, serial, options, split, profile, keep,
                fields, values, response, note, validation } };
            var scroll = new ScrollViewer { MaxHeight = Math.Max(220, Math.Min(540, Root.ActualHeight - 235)), Content = stack, Padding = new Thickness(0, 0, 14, 0) };
            static void Show(UIElement e, bool yes) => e.Visibility = yes ? Visibility.Visible : Visibility.Collapsed;
            void Update()
            {
                int m = mode.SelectedIndex;
                bool uart = m is 1 or 4;
                bool hasSerial = uart || m == 0 && cap.Buses.Any(x => x.Kind == LogicKind.Uart);
                Show(auto, m == 0); Show(manual, m != 0); Show(extra, m == 2);
                Show(spi, m == 2); Show(serial, uart); Show(options, m is 1 or 2 or 4);
                Show(reject, uart); Show(lineBreak, m != 4);
                Show(profile, m != 4);
                Show(keep, m != 4 && profile.SelectedIndex == 2 && _importedLogic != null);
                Show(fields, m != 4 && profile.SelectedIndex == 3); Show(values, fields.Visibility == Visibility.Visible);
                Show(split, hasSerial && (m == 4 || profile.SelectedIndex is 0 or 3));
                Show(response, hasSerial);
                a.Header = m switch { 2 => "CLK", 3 => "SCL", _ => "串口 A" };
                b.Header = m switch { 2 => "MOSI", 3 => "SDA", _ => "串口 B (可选)" };
                invert.Content = m == 2 ? "CS 高有效" : "反相";
                reverse.Content = m == 2 ? "低位先发" : "高位先发";
                note.Text = hasSerial ? "可选两路串口测量请求结束到首帧应答的间隔。连续请求按最后一帧计，不按指令配对。" : "";
                if (profile.SelectedIndex is 1 or 2 && m != 4) note.Text += " 协议按各数据线独立匹配完整帧，替代串口分行。";
            }
            void Fill(LogicBus bus)
            {
                a.SelectedIndex = Index(bus.A);
                b.SelectedIndex = Index(bus.B);
                c.SelectedIndex = Index(bus.C); cs.SelectedIndex = Index(bus.Select);
                baud.Text = bus.Baud.ToString();
                parity.SelectedIndex = Math.Clamp(bus.Parity, 0, 2);
                bits.SelectedIndex = bus.Bits == 7 ? 0 : 1;
                stops.SelectedIndex = bus.Stops == 2 ? 1 : 0;
                invert.IsChecked = bus.Invert; reverse.IsChecked = bus.Reverse; reject.IsChecked = bus.RejectGlitches;
                spi.SelectedIndex = Math.Clamp(bus.Mode, 0, 3);
                if (bus.Kind is LogicKind.Uart or LogicKind.Modbus)
                {
                    var pair = plan.Buses.FirstOrDefault(x => x.Kind == bus.Kind && x.A != bus.A && x.Baud == bus.Baud);
                    b.SelectedIndex = pair == null ? 0 : Index(pair.A);
                }
            }
            Fill(plan.Buses[0]);
            mode.SelectionChanged += (_, _) =>
            {
                if (mode.SelectedIndex > 0)
                {
                    var kind = (LogicKind)(mode.SelectedIndex - 1);
                    Fill(cap.Buses.FirstOrDefault(x => x.Kind == kind) ?? new LogicBus(kind, pins[0].Id));
                }
                tx.SelectedIndex = rx.SelectedIndex = 0;
                Update();
            };
            profile.SelectionChanged += (_, _) => Update();
            Update();
            LogicPlan? next = null;
            PayloadField? nextField = null;
            int chosen = 0;
            var dialog = Dialog("解码设置", scroll, "应用并解析");
            dialog.PrimaryButtonClick += (_, e) =>
            {
                try
                {
                    int m = mode.SelectedIndex;
                    int pinA = Pin(a), pinB = Pin(b);
                    if (m != 0 && pinA < 0) throw new ArgumentException("请选择第一路信号。");
                    LogicBus[] buses;
                    if (m == 0) buses = cap.Buses;
                    else if (m == 2) buses = [new(LogicKind.Spi, pinA, pinB, Pin(c), Pin(cs),
                        Mode: spi.SelectedIndex, Invert: invert.IsChecked == true, Reverse: reverse.IsChecked == true)];
                    else if (m == 3) buses = [new(LogicKind.I2c, pinA, pinB)];
                    else
                    {
                        var first = new LogicBus(m == 4 ? LogicKind.Modbus : LogicKind.Uart, pinA, Baud: int.Parse(baud.Text),
                            Invert: invert.IsChecked == true, Reverse: reverse.IsChecked == true, Bits: bits.SelectedIndex + 7,
                            Parity: parity.SelectedIndex, Stops: stops.SelectedIndex + 1, RejectGlitches: reject.IsChecked == true);
                        if (pinA == pinB) throw new ArgumentException("请选择不同的串口通道。");
                        buses = pinB < 0 ? [first] : [first, first with { A = pinB }];
                    }
                    if (buses.Length == 0) throw new ArgumentException("未识别到文件配置，请手动指定。");
                    int request = Pin(tx), reply = Pin(rx);
                    bool HasSerial(int pin) => buses.Any(x => x.A == pin && x.Kind is LogicKind.Uart or LogicKind.Modbus);
                    if ((request >= 0 || reply >= 0) && (request == reply || !HasSerial(request) || !HasSerial(reply)))
                        throw new ArgumentException("请选择已启用的两路不同串口，或同时设为「无」。");
                    chosen = m == 4 ? 0 : profile.SelectedIndex;
                    nextField = chosen == 3 ? new PayloadField { Name = "字段值", Type = typeOptions[type.SelectedIndex], Order = (string)order.SelectedItem,
                        ByteOffset = int.Parse(offset.Text), Scale = double.Parse(scale.Text) } : null;
                    nextField?.Validate(FrameSpec.MaxSize);
                    next = new(buses, chosen == 1 ? SessionProtocol() : null, request, reply,
                        response.Visibility == Visibility.Visible ? int.Parse(timeout.Text) : 1000,
                        split.Visibility == Visibility.Visible ? double.Parse(gap.Text) : 3.5, lineBreak.IsChecked == true);
                }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    validation.Text = ex.Message;
                    scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                }
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || next == null || _closed) return;
            await LogicWork("解码", async token =>
            {
                if (chosen == 2)
                {
                    FrameSpec? spec = keep.IsChecked == true ? _importedLogic : null;
                    if (spec == null)
                    {
                        var path = await PickOpen(".fuaprotocol", ".json");
                        if (path == null || _closed) return;
                        spec = await Task.Run(() => WirePackage.Read(path), token);
                    }
                    next = next with { Protocol = spec };
                }
                var decoded = await Task.Run(() => LogicDecoder.Decode(cap, next, token), token);
                token.ThrowIfCancellationRequested();
                if (chosen == 2) _importedLogic = next.Protocol;
                _profileIndex = chosen;
                _logicAuto = mode.SelectedIndex == 0;
                foreach (var bus in next.Buses) foreach (var pin in bus.Pins) _visiblePins.Add(pin);
                SetLogicReport(new(cap, next, decoded, nextField));
            });
        }
        catch (Exception ex) { Notify("解码设置失败。" + ex.Message); }
    }
}
