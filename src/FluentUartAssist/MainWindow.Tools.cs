using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private enum ToolPane { Library, Check, Ascii, Batch, Answer, Modbus, History }
    private static readonly (string Title, string Icon)[] Tools =
    [
        ("快捷指令", "\uE734"), ("校验计算", "\uE8EF"), ("ASCII 码表", "\uE80A"),
        ("批量发送", "\uE8FD"), ("自动应答", "\uE8BD"), ("Modbus 指令", "\uE9D9"), ("发送历史", "\uE81C")
    ];
    private ToolPane _tool;
    private bool _toolsReady;
    private byte[] _calcData = [], _calcBytes = [], _modbusBytes = [];
    private static readonly (byte Code, string Label)[] Functions =
    [
        (1, "读线圈"), (2, "读离散输入"), (3, "读保持寄存器"), (4, "读输入寄存器"),
        (5, "写单个线圈"), (6, "写单个寄存器"), (15, "写多个线圈"), (16, "写多个寄存器")
    ];

    private void InitializeTools()
    {
        CalcAlgorithm.ItemsSource = CheckAlgorithm.Presets.Select(a => a.Name).ToArray();
        CalcAlgorithm.SelectedIndex = 0;
        CalcAlgorithm.SelectionChanged += (_, _) => SetCrcPreset();
        // Text set while a collapsed WinUI editor is awaiting its first load can precede TextChanged.
        CalcInput.Loaded += (_, _) => Calculate();
        foreach (var box in new[] { CalcInput, CrcPoly, CrcInit, CrcXor }) box.TextChanged += (_, _) => Calculate();
        foreach (var check in new[] { CrcRefIn, CrcRefOut, CalcHigh }) check.Click += (_, _) => Calculate();
        CalcRadix.SelectionChanged += (_, _) => Calculate();
        CalcInputMode.SelectionChanged += (_, _) => Calculate();
        AsciiQuery.TextChanged += (_, _) => SearchAscii();
        AsciiQuery.Loaded += (_, _) => SearchAscii();
        AsciiList.SelectionChanged += (_, _) => UpdateTools();
        MbFunction.ItemsSource = Functions.Select(f => $"{f.Code:X2}   {f.Label}").ToArray();
        MbFunction.SelectedIndex = 2;
        MbFunction.SelectionChanged += (_, _) => GenerateModbus();
        MbMode.SelectionChanged += (_, _) => GenerateModbus();
        MbArgument.Loaded += (_, _) => GenerateModbus();
        MbHex.Click += (_, _) => GenerateModbus();
        foreach (var box in new[] { MbUnit, MbAddress, MbTx, MbArgument }) box.TextChanged += (_, _) => GenerateModbus();
        _batchEditor = new(this, false);
        _replyEditor = new(this, true);
        foreach (var pane in Enum.GetValues<ToolPane>()) DefinePane(pane);
        _toolsReady = true;
        SetCrcPreset();
        GenerateModbus();
        SearchAscii();
    }

    private void OpenToolMenu(object sender, RoutedEventArgs args)
    {
        if (NetworkDragHint.Visibility == Visibility.Visible) return;
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var pane in _order.Append(ToolPane.Modbus))
        {
            var entry = Tools[(int)pane];
            var item = new MenuFlyoutItem { Text = entry.Title, Icon = new FontIcon { Glyph = entry.Icon } };
            item.Click += (_, _) => ShowTool(pane);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var settings = new MenuFlyoutItem { Text = "自定义工具栏", Icon = new FontIcon { Glyph = "\uE713" } };
        settings.Click += (_, _) =>
        {
            OpenSettings(this, new());
            DispatcherQueue.TryEnqueue(() => ToolSettings.StartBringIntoView());
        };
        menu.Items.Add(settings);
        menu.ShowAt((FrameworkElement)sender);
    }

    private void CloseDock(object sender, RoutedEventArgs args)
    {
        Dock.Visibility = Visibility.Collapsed;
        SyncRail();
    }

    private void ShowTool(ToolPane pane)
    {
        var current = DefinePane(pane);
        if (FocusFloating(current.Page)) return;
        ShowSerial(false);
        FocusLog.IsChecked = false;
        _tool = pane;
        (ToolTitle.Text, ToolIcon.Glyph) = Tools[(int)pane];
        Dock.Visibility = Visibility.Visible;
        foreach (var item in _targets.Values)
            if (item.Pane != null && !_floating.ContainsKey(item.Page))
                item.Page.Visibility = ShowFlash(item.Page == current.Page);
        if (pane == ToolPane.History) RenderCommands(true);
        if (pane is ToolPane.Batch or ToolPane.Answer) Editor(pane).BuildPlan();
        SyncRail();
        UpdateTools();
    }

    private void UpdateTools()
    {
        if (!_toolsReady) return;
        CalcCopy.IsEnabled = _calcBytes.Length > 0;
        CalcFill.IsEnabled = _job == null && _calcBytes.Length > 0 && _calcData.Length + _calcBytes.Length <= Packet.MaxLength;
        MbCopy.IsEnabled = _modbusBytes.Length > 0;
        MbFill.IsEnabled = _job == null && MbCopy.IsEnabled;
        MbSend.IsEnabled = CanSend && MbCopy.IsEnabled;
        var code = AsciiList.SelectedItem as AsciiCode;
        AsciiCopy.IsEnabled = code != null;
        AsciiFill.IsEnabled = code != null && _job == null;
        AsciiHint.Text = code == null ? "没有匹配的字符" :
            $"{code.Symbol}   ·   DEC {code.Decimal}   ·   HEX {code.Hex}   ·   {code.Escaped}";
        _batchEditor.UpdatePlan();
        _replyEditor.UpdatePlan();
    }

    private void CopyValue(string text)
    {
        if (text.Length == 0) return;
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception ex) { Notify("复制失败。" + ex.Message); }
    }

    private void SearchAscii()
    {
        string query = AsciiQuery.Text;
        var items = AsciiCode.All.Where(c => c.Matches(query)).ToArray();
        AsciiList.ItemsSource = items;
        AsciiList.SelectedItem = items.FirstOrDefault(c => c.Symbol == query || c.Decimal == query)
            ?? items.FirstOrDefault();
        if (AsciiList.SelectedItem is { } selected) AsciiList.ScrollIntoView(selected);
        UpdateTools();
    }

    private void CopyAscii(object sender, RoutedEventArgs args)
    {
        if (AsciiList.SelectedItem is AsciiCode code) CopyValue(code.Value.ToString("X2"));
    }

    private void AppendAscii(object sender, RoutedEventArgs args)
    {
        if (_job != null || AsciiList.SelectedItem is not AsciiCode code) return;
        try
        {
            var item = code.AppendTo(CurrentCommand());
            if (item.Build().Error is { } error) throw new ArgumentException(error);
            if (item.Payload.Length > Draft.MaxLength) throw new ArgumentException("超出发送框长度。");
            Fill(item);
            Draft.SelectionStart = Draft.Text.Length;
        }
        catch (ArgumentException ex) { Notify(ex.Message); }
    }

    private void RestoreCrc(object sender, RoutedEventArgs args) => SetCrcPreset();
    private void SetCrcPreset()
    {
        if (CalcAlgorithm.SelectedIndex < 0) return;
        var algo = CheckAlgorithm.Presets[CalcAlgorithm.SelectedIndex];
        CrcSettings.Visibility = algo.Crc == null ? Visibility.Collapsed : Visibility.Visible;
        CalcHigh.IsEnabled = algo.Width > 8;
        CalcHigh.IsChecked = CalcAlgorithm.SelectedIndex != 0 && algo.Width > 8;
        if (algo.Crc is { } crc)
        {
            string Hex(uint n) => "0x" + n.ToString("X" + crc.Width / 4);
            CrcPoly.Text = Hex(crc.Polynomial);
            CrcInit.Text = Hex(crc.Initial);
            CrcXor.Text = Hex(crc.XorOut);
            CrcRefIn.IsChecked = crc.ReflectInput;
            CrcRefOut.IsChecked = crc.ReflectOutput;
        }
        Calculate();
    }

    private void Calculate()
    {
        if (!_toolsReady || CalcAlgorithm.SelectedIndex < 0) return;
        _calcBytes = [];
        CalcOutput.Text = "";
        bool hex = CalcInputMode.SelectedIndex == 0;
        CalcInput.PlaceholderText = hex ? "输入十六进制字节，如 01 03 00 00 00 01" : "输入 ASCII 字符，如 123456789";
        try
        {
            _calcData = CheckAlgorithm.Input(CalcInput.Text, hex);
            var preset = CheckAlgorithm.Presets[CalcAlgorithm.SelectedIndex];
            var algo = preset.Crc == null ? preset : preset with { Crc = new(preset.Width,
                CheckAlgorithm.ParseHex(CrcPoly.Text), CheckAlgorithm.ParseHex(CrcInit.Text), CheckAlgorithm.ParseHex(CrcXor.Text),
                CrcRefIn.IsChecked == true, CrcRefOut.IsChecked == true) };
            if (_calcData.Length == 0) { CalcStatus.Text = "输入数据后自动计算"; return; }
            uint value = algo.Calculate(_calcData);
            _calcBytes = algo.ToBytes(value, CalcHigh.IsChecked == true);
            CalcOutput.Text = CalcRadix.SelectedIndex == 0 ? Packet.FormatHex(_calcBytes) : value.ToString();
            CalcStatus.Text = $"{_calcData.Length:N0} B  ·  {(algo == preset ? preset.Name : $"自定义 CRC-{algo.Width}")}  ·  0x" +
                value.ToString("X" + algo.Width / 4) +
                (_calcData.Length + _calcBytes.Length > Packet.MaxLength ? "  ·  整帧超出 64 KiB" : "");
        }
        catch (ArgumentException ex) { CalcStatus.Text = ex.Message; }
        finally { UpdateTools(); }
    }

    private void ReadCalcDraft(object sender, RoutedEventArgs args)
    {
        var packet = (CurrentCommand() with { Check = Checksum.None }).Build();
        if (packet.Bytes.Length == 0) { Notify(packet.Error ?? "发送框为空。"); return; }
        CalcInputMode.SelectedIndex = 0;
        CalcInput.Text = Packet.FormatHex(packet.Bytes);
        Calculate();
    }

    private void CopyCalc(object sender, RoutedEventArgs args) => CopyValue(CalcOutput.Text);
    private void FillCalc(object sender, RoutedEventArgs args)
    {
        if (!CalcFill.IsEnabled) return;
        Repeat.IsChecked = false;
        Fill(new("校验帧", Packet.FormatHex([.. _calcData, .. _calcBytes]), WireFormat.Hex));
    }

    private ModbusRequest RequestFrame() => new((ModbusMode)MbMode.SelectedIndex, Functions[MbFunction.SelectedIndex].Code,
        MbUnit.Text, MbAddress.Text, MbArgument.Text, MbTx.Text);

    private void GenerateModbus()
    {
        if (!_toolsReady || MbFunction.SelectedIndex < 0 || MbMode.SelectedIndex < 0) return;
        _modbusBytes = [];
        MbPreview.Text = "";
        var request = RequestFrame();
        bool tcp = request.Mode == ModbusMode.Tcp;
        MbHex.Visibility = request.Mode == ModbusMode.Ascii ? Visibility.Visible : Visibility.Collapsed;
        MbUnit.Header = tcp ? "单元 ID" : "从站地址";
        MbTx.Visibility = tcp ? Visibility.Visible : Visibility.Collapsed;
        (MbArgument.Header, MbHint.Text) = request.Function switch
        {
            1 or 2 => ("读取数量", "可读 1 至 2000 位。"),
            3 or 4 => ("寄存器数量", "可读 1 至 125 个寄存器。"),
            5 => ("线圈状态", "输入 1 打开或 0 关闭。"),
            6 => ("写入值", "填写 0 至 65535。"),
            15 => ("线圈状态列表", "用空格或逗号分隔 0 和 1，最多 1968 个。"),
            _ => ("寄存器值列表", "用空格或逗号分隔数值，最多 123 个。")
        };
        MbHint.Text += " 数值支持十进制和 0x 前缀。" + (tcp ? " TCP 只组帧，发送仍走当前串口。" : "");
        try
        {
            _modbusBytes = request.Build();
            MbPreview.Text = ModbusText();
            MbStatus.Text = $"{_modbusBytes.Length} B  ·  " + (request.Mode switch
            {
                ModbusMode.Rtu => "已附加 CRC-16/MODBUS",
                ModbusMode.Ascii => "含 LRC 和 CRLF，复制当前格式，填入完整 HEX 字节",
                _ => "含 MBAP 报文头"
            });
            if (!tcp && _modbusBytes[0] == 0) MbStatus.Text += "  ·  广播写入";
        }
        catch (ArgumentException ex) { MbStatus.Text = ex.Message; }
        UpdateTools();
    }

    private string ModbusText() => MbMode.SelectedIndex == (int)ModbusMode.Ascii && MbHex.IsChecked != true
        ? Encoding.ASCII.GetString(_modbusBytes) : Packet.FormatHex(_modbusBytes);
    private void CopyModbus(object sender, RoutedEventArgs args) => CopyValue(ModbusText());
    private CommandSpec ModbusCommand() => new("Modbus " + Functions[MbFunction.SelectedIndex].Label,
        Packet.FormatHex(_modbusBytes), WireFormat.Hex, Group: "Modbus");

    private void FillModbus(object sender, RoutedEventArgs args)
    {
        if (!MbFill.IsEnabled) return;
        Repeat.IsChecked = false;
        Fill(ModbusCommand());
    }

    private async void SendModbus(object sender, RoutedEventArgs args)
    {
        if (!CanSend || _modbusBytes.Length == 0 || _session is not { } port) return;
        var request = RequestFrame();
        var command = ModbusCommand();
        if (request.Write || request.Mode == ModbusMode.Tcp)
        {
            string detail = $"{port.Options.PortName}  ·  {MbFunction.SelectedItem}\n{MbStatus.Text}\n\n{command.Payload}";
            if (await Dialog("确认发送到当前串口", new ScrollViewer { MaxHeight = 250,
                Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 386 } }, "发送").ShowAsync()
                != ContentDialogResult.Primary || _session != port) return;
        }
        await SendOnce(command);
    }
}
