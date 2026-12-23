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
        var channels = _logicOrder.Select(cap.Channel).ToArray();
        string Activity(LogicChannel c) => _series == null ? $"{c.Edges.Length:N0} 次跳变" : HasTransitions(c) ? "有跳变" : "无跳变";
        var checks = channels.Select(c => new CheckBox { Content = $"{ChannelLabel(c)}    ·    {Activity(c)}", IsChecked = _visiblePins.Contains(c.Id) }).ToArray();
        box.Children.Add(new TextBlock { Text = "双击左侧通道名称修改名称、颜色和高度。拖动名称排序，拖动名称下方的短线调整高度。", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        var active = new Button { Content = "仅选有跳变的通道", IsEnabled = channels.Any(HasTransitions) };
        var all = new Button { Content = "全选" };
        active.Click += (_, _) => { for (int i = 0; i < checks.Length; i++) checks[i].IsChecked = HasTransitions(channels[i]); };
        all.Click += (_, _) => { foreach (var check in checks) check.IsChecked = true; };
        box.Children.Add(FormLine(active, all));
        foreach (var check in checks) box.Children.Add(check);
        var dlg = Dialog("显示通道", new ScrollViewer { MaxHeight = 360, Content = box }, "应用", LogicLayout);
        if (!_logicOrder.SequenceEqual(_logicOrder.Order())) dlg.SecondaryButtonText = "按编号重排";
        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.None || _closed || _capture != cap) return;
        if (!checks.Any(c => c.IsChecked == true)) { Notify("至少显示一个通道。"); return; }
        _visiblePins.Clear();
        for (int i = 0; i < checks.Length; i++) if (checks[i].IsChecked == true) _visiblePins.Add(channels[i].Id);
        if (result == ContentDialogResult.Secondary) _logicOrder = _logicOrder.Order().ToArray();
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
        if (_capture is not { } cap || _logic == null || _logicJob != null || _sampleStop != null) return;
        try
        {
            var plan = _logic.Plan;
            var pins = cap.Channels;
            int Pin(ComboBox box) => box.SelectedIndex <= 0 ? -1 : pins[box.SelectedIndex - 1].Id;
            int Index(int id) => Array.FindIndex(pins, p => p.Id == id) + 1;
            ComboBox Line(string label, int id = -1) => OptionsBox(label, ["无", .. pins.Select(ChannelLabel)], Index(id));
            var drafts = plan.Buses.ToList();
            var decoder = OptionsBox("当前解码器", [], -1);
            var add = new Button { Content = "添加", VerticalAlignment = VerticalAlignment.Bottom };
            var remove = new Button { Content = "删除", VerticalAlignment = VerticalAlignment.Bottom };
            var reset = new Button { Content = "还原", IsEnabled = cap.Buses.Length > 0, VerticalAlignment = VerticalAlignment.Bottom };
            ToolTipService.SetToolTip(reset, "还原文件中的解码器列表");
            var selector = FormLine(decoder, add, remove, reset);
            for (int i = 1; i < selector.ColumnDefinitions.Count; i++) selector.ColumnDefinitions[i].Width = GridLength.Auto;
            string[] busTypes = ["UART", "SPI", "I²C", "Modbus RTU"];
            var mode = OptionsBox("总线", busTypes, 0);
            var format = OptionsBox("显示格式", ["自动", "ASCII", "HEX", "DEC", "BIN", "OCT"], 0);
            var use = new CheckBox { Content = "此解码器使用下方协议", MinWidth = 0 };
            var mixed = new CheckBox { Content = "UART 混合解析 · AT / 文本 / 协议 / HEX",
                IsChecked = _profileIndex is not (1 or 2) || plan.Mixed, MinWidth = 0 };
            ComboBox a = Line("信号"), b = Line("信号"), c = Line("MISO"), cs = Line("CS");
            var encoding = OptionsBox("文本编码", LogicEncodings, 0);
            ToolTipService.SetToolTip(encoding, "自动逐帧尝试 UTF-8、GB2312 / GBK。无法解码时保留 HEX。");
            var baud = InputBox("波特率", 115200);
            var parity = OptionsBox("校验", ["无", "偶", "奇"], 0);
            var bits = OptionsBox("数据位", ["7", "8"], 1);
            var stops = OptionsBox("停止位", ["1", "2"], 0);
            var invert = new CheckBox { Content = "反相", MinWidth = 0 };
            var reverse = new CheckBox { Content = "高位先发", MinWidth = 0 };
            var reject = new CheckBox { Content = "过滤起始毛刺", MinWidth = 0 };
            ToolTipService.SetToolTip(reject, "忽略空闲高电平不足 0.35 位的起始沿，保留原始波形");
            using var suggestions = new LogicUartPanel(cap, () => (Pin(a), reverse.IsChecked == true, reject.IsChecked == true), candidate =>
            {
                baud.Text = candidate.Baud.ToString();
                bits.SelectedIndex = candidate.Bits - 7;
                parity.SelectedIndex = candidate.Parity;
                stops.SelectedIndex = candidate.Stops - 1;
                invert.IsChecked = candidate.Invert;
            }, _series, CurrentView);
            reverse.Click += (_, _) => suggestions.Reset();
            reject.Click += (_, _) => suggestions.Reset();
            var lineBreak = new CheckBox { Content = "文本按 LF 分行", IsChecked = plan.SplitLines, MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Bottom };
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
            var kindRow = FormLine(mode, format);
            var pinHint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = .8 };
            var manual = FormLine(a, b);
            Grid.SetColumn(encoding, 1);
            manual.Children.Add(encoding);
            var extra = FormLine(c, cs);
            var serial = FormLine(baud, bits, parity, stops);
            serial.ColumnDefinitions[0].Width = new GridLength(1.6, GridUnitType.Star);
            var options = FormLine(invert, reverse, reject);
            var split = FormLine(gap, lineBreak);
            var response = FormLine(tx, rx, timeout);
            var fields = FormLine(type, order);
            var values = FormLine(offset, scale);
            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .8 };
            var validation = new InfoBar { IsClosable = false };
            var stack = new StackPanel { Spacing = 8, Children = { selector, kindRow, pinHint, manual, extra, spi, serial, options, suggestions.View, use,
                new Border { Height = 1, Background = LogicBrush(0), Opacity = .25 },
                new TextBlock { Text = "共用解析规则", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                profile, keep, mixed, fields, values, split, response, note } };
            var scroll = new ScrollViewer { MaxHeight = Math.Max(220, Math.Min(540, Root.ActualHeight - 235)), Content = stack, Padding = new Thickness(0, 0, 14, 0) };
            static void Show(UIElement e, bool yes) => e.Visibility = yes ? Visibility.Visible : Visibility.Collapsed;
            // Keep feedback next to Apply even when the editor is scrolled.
            var body = new Grid { MaxHeight = scroll.MaxHeight, RowDefinitions = { new(), new() { Height = GridLength.Auto } } };
            Grid.SetRow(validation, 1);
            body.Children.Add(scroll);
            body.Children.Add(validation);
            var dialog = Dialog("解码设置", body, "应用并解析", LogicLayout);
            int current = -1;
            bool filling = false;
            void Feedback(string? message, bool trial = false)
            {
                validation.Severity = trial ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                validation.Message = message ?? "";
                validation.IsOpen = message != null;
            }
            void CheckRate()
            {
                if (filling) return;
                if (current < 0 || (LogicKind)mode.SelectedIndex is not (LogicKind.Uart or LogicKind.Modbus))
                {
                    Feedback(null);
                    return;
                }
                int.TryParse(baud.Text, out int rate);
                Feedback(LogicSerialRate.Guidance(cap.Rate, rate, Pin(a)),
                    Pin(a) >= 0 && LogicSerialRate.IsTrial(cap.Rate, rate));
            }
            void Update()
            {
                if (current < 0) return;
                var kind = (LogicKind)mode.SelectedIndex;
                bool uart = kind is LogicKind.Uart or LogicKind.Modbus;
                bool Any(LogicKind k) => kind == k || drafts.Where((_, i) => i != current).Any(d => d.Kind == k);
                bool hasUart = Any(LogicKind.Uart), hasSerial = hasUart || Any(LogicKind.Modbus);
                bool protocol = profile.SelectedIndex is 1 or 2;
                Show(pinHint, !uart);
                pinHint.Text = kind == LogicKind.Spi ? "核对时钟和数据线。MOSI、MISO 至少选择一路，CS 可选。" :
                    "核对 SCL 时钟和 SDA 数据线，解析地址、读写方向和应答。";
                Show(extra, kind == LogicKind.Spi); Show(b, !uart);
                Show(encoding, kind == LogicKind.Uart);
                manual.ColumnDefinitions[1].Width = kind == LogicKind.Modbus ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
                Show(spi, kind == LogicKind.Spi); Show(serial, uart); Show(options, kind != LogicKind.I2c);
                Show(suggestions.View, uart);
                Show(reject, uart); Show(lineBreak, hasUart);
                Show(keep, profile.SelectedIndex == 2 && _importedLogic != null);
                Show(mixed, protocol && hasUart);
                Show(use, protocol && kind != LogicKind.Modbus && (kind == LogicKind.Uart || !hasUart || mixed.IsChecked != true));
                Show(fields, profile.SelectedIndex == 3); Show(values, profile.SelectedIndex == 3);
                Show(split, hasSerial); Show(response, hasSerial);
                a.Header = kind switch { LogicKind.Spi => "CLK", LogicKind.I2c => "SCL", _ => "串口通道" };
                b.Header = kind == LogicKind.Spi ? "MOSI" : "SDA";
                invert.Content = kind == LogicKind.Spi ? "CS 高有效" : "反相";
                reverse.Content = kind == LogicKind.Spi ? "低位先发" : "高位先发";
                note.Text = protocol ? hasUart && mixed.IsChecked == true
                    ? "先识别 UART 协议帧，余下数据按行和空闲间隔分组。其他总线保留原始解码。"
                    : "勾选使用协议的解码器只列出协议候选帧。Modbus RTU 独立解码。"
                    : "切换解码器保留编辑，应用时一起生效。";
                if (hasSerial) note.Text += " 可指定两路串口测量首应答间隔。";
                CheckRate();
            }
            void SaveDraft()
            {
                if (current < 0) return;
                int.TryParse(baud.Text, out int rate);
                var kind = (LogicKind)mode.SelectedIndex;
                LogicBus value = kind switch
                {
                    LogicKind.Spi => new(kind, Pin(a), Pin(b), Pin(c), Pin(cs),
                        Mode: spi.SelectedIndex, Invert: invert.IsChecked == true, Reverse: reverse.IsChecked == true),
                    LogicKind.I2c => new(kind, Pin(a), Pin(b)),
                    _ => new(kind, Pin(a), Baud: rate, Invert: invert.IsChecked == true, Reverse: reverse.IsChecked == true,
                        Bits: bits.SelectedIndex + 7, Parity: parity.SelectedIndex, Stops: stops.SelectedIndex + 1,
                        RejectGlitches: reject.IsChecked == true)
                };
                drafts[current] = value with { Format = (LogicRadix)format.SelectedIndex, UseProtocol = use.IsChecked == true,
                    TextEncoding = kind == LogicKind.Uart ? (LogicEncoding)encoding.SelectedIndex : LogicEncoding.Auto };
            }
            void Select(int index)
            {
                filling = true;
                suggestions.Reset();
                current = index;
                decoder.ItemsSource = drafts.Select((d, i) => DecoderTitle(i, d.Kind, d.A)).ToArray();
                decoder.SelectedIndex = current;
                remove.IsEnabled = drafts.Count > 0;
                add.IsEnabled = drafts.Count < 64;
                foreach (var child in stack.Children.Skip(1)) Show(child, current >= 0);
                dialog.PrimaryButtonText = current >= 0 ? "应用并解析" : "应用";
                if (current < 0)
                {
                    filling = false;
                    Feedback(null);
                    note.Text = "没有解码器。点击「应用」仅保留原始波形。";
                    Show(note, true);
                    return;
                }
                var bus = drafts[index];
                mode.SelectedIndex = (int)bus.Kind;
                format.SelectedIndex = (int)bus.Format;
                encoding.SelectedIndex = (int)bus.TextEncoding;
                use.IsChecked = bus.UseProtocol;
                a.SelectedIndex = Index(bus.A);
                b.SelectedIndex = Index(bus.B);
                c.SelectedIndex = Index(bus.C); cs.SelectedIndex = Index(bus.Select);
                baud.Text = bus.Baud.ToString();
                parity.SelectedIndex = Math.Clamp(bus.Parity, 0, 2);
                bits.SelectedIndex = bus.Bits == 7 ? 0 : 1;
                stops.SelectedIndex = bus.Stops == 2 ? 1 : 0;
                invert.IsChecked = bus.Invert; reverse.IsChecked = bus.Reverse; reject.IsChecked = bus.RejectGlitches;
                spi.SelectedIndex = Math.Clamp(bus.Mode, 0, 3);
                filling = false;
                Update();
            }
            string DecoderTitle(int index, LogicKind kind, int pin) =>
                $"{index + 1} · {busTypes[(int)kind]} · {(pin < 0 ? "未选择" : $"CH{pin}")}";
            void RefreshTitle()
            {
                if (filling || current < 0 || mode.SelectedIndex < 0) return;
                filling = true;
                var labels = drafts.Select((d, i) => DecoderTitle(i, d.Kind, d.A)).ToArray();
                labels[current] = DecoderTitle(current, (LogicKind)mode.SelectedIndex, Pin(a));
                decoder.ItemsSource = labels;
                decoder.SelectedIndex = current;
                filling = false;
            }
            decoder.SelectionChanged += (_, _) =>
            {
                if (filling || decoder.SelectedIndex < 0 || current == decoder.SelectedIndex) return;
                SaveDraft();
                Select(decoder.SelectedIndex);
            };
            void AddDecoder(LogicKind kind)
            {
                if (drafts.Count >= 64) { Feedback("最多可配置 64 个解码器。"); return; }
                SaveDraft();
                drafts.Add(LogicBus.Draft(kind, VisibleDetail ?? cap, drafts, ChannelName));
                Select(drafts.Count - 1);
                scroll.ChangeView(null, 0, null, true);
            }
            var choices = ButtonMenu.Create();
            foreach (var kind in Enum.GetValues<LogicKind>())
            {
                var item = new MenuFlyoutItem
                {
                    Text = busTypes[(int)kind],
                    IsEnabled = pins.Length >= 2 || kind is LogicKind.Uart or LogicKind.Modbus
                };
                item.Click += (_, _) => AddDecoder(kind);
                choices.Items.Add(item);
            }
            add.Flyout = choices;
            remove.Click += (_, _) =>
            {
                drafts.RemoveAt(current);
                bool Serial(int pin) => drafts.Any(d => d.A == pin && d.Kind is LogicKind.Uart or LogicKind.Modbus);
                if (!Serial(Pin(tx)) || !Serial(Pin(rx))) tx.SelectedIndex = rx.SelectedIndex = 0;
                if (drafts.Count == 0 || profile.SelectedIndex is 1 or 2 && !drafts.Any(d => d.UseProtocol && d.Kind != LogicKind.Modbus))
                    profile.SelectedIndex = 0;
                Select(Math.Min(current, drafts.Count - 1));
            };
            reset.Click += (_, _) => { drafts = cap.Buses.ToList(); Select(0); };
            mode.SelectionChanged += (_, _) => { if (!filling) { suggestions.Reset(); RefreshTitle(); Update(); } };
            a.SelectionChanged += (_, _) => { suggestions.Reset(); RefreshTitle(); CheckRate(); };
            baud.TextChanged += (_, _) => CheckRate();
            profile.SelectionChanged += (_, _) => Update();
            mixed.Click += (_, _) => Update();
            if (drafts.Count > 0)
                Select(sender is Button { Tag: int index } && index >= 0 && index < drafts.Count ? index : 0);
            if (sender is Button { Tag: string name } && Enum.TryParse<LogicKind>(name, out var requested))
                AddDecoder(requested);
            else if (sender is LogicBus shortcut)
            {
                int match = drafts.FindIndex(d => d.Kind == shortcut.Kind && d.A == shortcut.A);
                if (match >= 0) Select(match);
                else if (drafts.Count < 64) { drafts.Add(shortcut); Select(drafts.Count - 1); }
                else throw new ArgumentException("最多可配置 64 个解码器。");
            }
            else if (drafts.Count == 0) AddDecoder(LogicKind.Uart);
            LogicPlan? next = null;
            PayloadField? nextField = null;
            int chosen = 0;
            dialog.PrimaryButtonClick += (_, e) =>
            {
                try
                {
                    SaveDraft();
                    var buses = drafts.ToArray();
                    if (buses.Length == 0) { next = new([]); return; }
                    for (int i = 0; i < buses.Length; i++)
                    {
                        var d = buses[i];
                        if (d.A < 0 || d.Kind == LogicKind.I2c && d.B < 0 ||
                            d.Kind == LogicKind.Spi && d.B < 0 && d.C < 0 ||
                            d.Pins.Distinct().Count() != d.Pins.Length ||
                            d.Kind is LogicKind.Uart or LogicKind.Modbus && !LogicSerialRate.CanDecode(cap.Rate, d.Baud))
                        {
                            Select(i);
                            string tip = d.Kind switch
                            {
                                LogicKind.Spi => "请选择 CLK 和至少一路 MOSI / MISO，各信号通道不能重复。",
                                LogicKind.I2c => "请选择不同通道的 SCL 和 SDA。",
                                _ => LogicSerialRate.Guidance(cap.Rate, d.Baud, d.A) ?? "请检查串口通道。"
                            };
                            if (d.Kind is LogicKind.Uart or LogicKind.Modbus && d.A >= 0)
                            {
                                baud.Focus(FocusState.Programmatic);
                                baud.SelectAll();
                            }
                            else a.Focus(FocusState.Programmatic);
                            throw new ArgumentException($"解码器 {i + 1} · {tip}");
                        }
                        if (buses.Take(i).Any(prev => prev.Kind == d.Kind && prev.Pins.SequenceEqual(d.Pins)))
                        {
                            Select(i);
                            a.Focus(FocusState.Programmatic);
                            throw new ArgumentException($"解码器 {i + 1} 的总线重复，请更换通道。");
                        }
                    }
                    int request = response.Visibility == Visibility.Visible ? Pin(tx) : -1;
                    int reply = response.Visibility == Visibility.Visible ? Pin(rx) : -1;
                    bool HasSerial(int pin) => buses.Any(x => x.A == pin && x.Kind is LogicKind.Uart or LogicKind.Modbus);
                    if ((request >= 0 || reply >= 0) && (request == reply || !HasSerial(request) || !HasSerial(reply)))
                        throw new ArgumentException("请选择已启用的两路不同串口，或同时设为「无」。");
                    chosen = profile.SelectedIndex;
                    bool combine = chosen is 1 or 2 && mixed.IsChecked == true && buses.Any(d => d.Kind == LogicKind.Uart);
                    if (chosen is 1 or 2 && !buses.Any(d => d.UseProtocol && d.Kind != LogicKind.Modbus && (!combine || d.Kind == LogicKind.Uart)))
                        throw new ArgumentException("请至少为一个适用的解码器勾选使用协议。");
                    nextField = chosen == 3 ? new PayloadField { Name = "字段值", Type = typeOptions[type.SelectedIndex], Order = (string)order.SelectedItem,
                        ByteOffset = int.Parse(offset.Text), Scale = double.Parse(scale.Text) } : null;
                    nextField?.Validate(FrameSpec.MaxSize);
                    next = new(buses, chosen == 1 ? SessionProtocol() : null, request, reply,
                        response.Visibility == Visibility.Visible ? int.Parse(timeout.Text) : 1000,
                        split.Visibility == Visibility.Visible ? double.Parse(gap.Text) : 3.5, lineBreak.IsChecked == true, combine);
                }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    Feedback(ex.Message);
                }
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || next == null || _closed || _capture != cap || AnalysisBusy) return;
            if (next.Buses.Length == 0)
            {
                _profileIndex = 0;
                _logicAuto = false;
                SetLogicReport(new(cap, next, []) { Pending = true });
                RememberDecoders(_logic);
                return;
            }
            await LogicWork("解码", async token =>
            {
                string? selectedPath = _protocolPath;
                if (chosen == 2)
                {
                    FrameSpec? spec = keep.IsChecked == true ? _importedLogic : null;
                    if (spec == null)
                    {
                        var path = await PickOpen(".fuaprotocol", ".json");
                        if (path == null || _closed) return;
                        spec = await Task.Run(() => WirePackage.Read(path), token);
                        selectedPath = path;
                    }
                    next = next with { Protocol = spec };
                }
                var decoded = await DecodeWave(new(cap, next, [], nextField), token);
                token.ThrowIfCancellationRequested();
                if (chosen == 2) { _importedLogic = next.Protocol; _protocolPath = selectedPath; }
                _profileIndex = chosen;
                _logicAuto = next.Buses.SequenceEqual(cap.Buses);
                foreach (var bus in next.Buses) foreach (var pin in bus.Pins) _visiblePins.Add(pin);
                SetLogicReport(decoded);
                RememberDecoders(decoded);
                if (decoded.Failure != null) Notify(decoded.EmptyReason!, InfoBarSeverity.Warning);
            });
        }
        catch (Exception ex) { Notify("解码设置失败。" + ex.Message); }
    }
}
