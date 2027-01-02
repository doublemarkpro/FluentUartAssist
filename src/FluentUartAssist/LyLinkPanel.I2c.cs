using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private string i2cKhz = "100", i2cAddress = "48", i2cRegister = "00", i2cLength = "2", i2cDelay = "500", i2cWrite = "";
    private int i2cWidth = 1;
    private LyLinkBusEntry? i2cScanResult;
    private Connection? i2cScanConnection;
    private int I2cClock => BusInteger(i2cKhz, 10, 400, "时钟 / kHz");
    private LyLinkBusRequest I2cCommand(bool write) => LyLinkBusRequest.I2c(i2cAddress, I2cClock, i2cRegister,
        Math.Min(2, i2cWidth), i2cWidth == 3, write ? 0 : BusInteger(i2cLength, 1, 256, "读取字节数"), write ? i2cWrite : null);

    private FrameworkElement I2cPage()
    {
        bool allowed = BusAllowed(i2cState);
        var read = Allow(Btn("读取", () => RunBus(i2cState, () => I2cCommand(false)), "\uE8A5", "blue"), allowed);
        var repeat = Allow(Btn("连续读取", () => RunBus(i2cState, () => I2cCommand(false), true), "\uE768"), allowed);
        var write = Allow(Btn("写入", () => RunBus(i2cState, () => I2cCommand(true)), "",
            i2cState.Real ? "red" : ""), allowed);
        var khz = BusInput("I²C 时钟", i2cKhz, s => i2cKhz = s, 4);
        var register = BusInput("寄存器地址", i2cRegister, s => i2cRegister = s, 6);
        register.IsEnabled = BusIdle && i2cWidth > 0;
        var width = Fill(Select("寄存器格式", ["无寄存器", "8 位", "16 位 · 高位先", "16 位 · 低位先"], i2cWidth,
            i => { i2cWidth = i; register.IsEnabled = BusIdle && i != 0; }));
        width.IsEnabled = BusIdle;
        var cells = new Dictionary<int, Button>();
        var pair = Mono("", 13, Blue);
        var scan = i2cScanResult;
        if (i2cState.Real && (session == null || session != i2cScanConnection)) scan = null;
        void Highlight(string text)
        {
            int current;
            try { pair.Text = LyLinkBusAnalysis.AddressPair(text); current = LyLinkBusRequest.HexNumber(text, 127, "地址"); }
            catch (ArgumentException) { pair.Text = "请输入 08 至 77 的 7 位地址"; current = -1; }
            foreach (var (address, button) in cells)
            {
                bool active = current == address;
                bool found = scan?.Rx.Contains((byte)address) == true;
                string bg = found ? dark ? "1B4438" : "E0F6ED" : active ? Soft : Bg;
                button.Background = B(bg);
                button.BorderBrush = B(active ? Blue : bg);
                button.BorderThickness = new(active ? 1.5 : 0);
                button.Foreground = B(found ? Green : active ? Blue : Muted);
            }
        }
        var addr = BusInput("7 位设备地址", i2cAddress, s => { i2cAddress = s; Highlight(s); }, 4);
        async void ConvertAddress()
        {
            if (!BusIdle) return;
            var input = BusInput("8 位地址", "", _ => { }, 4);
            input.PlaceholderText = "如 90 或 91";
            if (!await Dialog("换算 8 位地址", Sized(V(8, input,
                Wrap("填写数据手册上的读或写地址，将去掉最低的方向位，换算为 7 位地址。", 13)), 340), "填入 7 位地址") || !BusIdle) return;
            try { addr.Text = $"{LyLinkBusAnalysis.AddressFromByte(input.Text):X2}"; }
            catch (ArgumentException ex) { Warn(ex.Message); }
        }
        var count = BusInput("读取长度", i2cLength, s => i2cLength = s, 3);
        var delay = BusInput("轮询间隔", i2cDelay, s => i2cDelay = s, 5);
        var payload = BusInput("写入内容", i2cWrite, s => i2cWrite = s, 1024, true);
        payload.PlaceholderText = "HEX，例如 01 20";
        var readInputs = BusFields((1, BusField("读取 / B", count)), (1, BusField("间隔 / ms", delay)));
        var readBack = new CheckBox { Content = "写后立即读取核对", IsChecked = i2cState.ReadBack, IsEnabled = BusIdle, FontSize = 13 };
        readBack.Click += (_, _) => i2cState.ReadBack = readBack.IsChecked == true;
        ToolTipService.SetToolTip(readBack, "只用于可立即回读的寄存器。只写、读取后清空或延迟生效的地址请勿勾选。");
        var registerPanel = Panel(V(9, Between(T("寄存器访问", 15, true), pair),
            BusFields((.95, BusField("地址 / HEX", addr)), (1.5, BusField("寄存器格式", width)),
                (1, BusField("寄存器 / HEX", register))),
            BusFields((1, readInputs), (-1, Anchor(H(6, read, repeat), 0, 19))),
            Rule(), BusField("写入数据 · 不含寄存器地址", payload),
            Between(readBack, write), Small("收发各限 256 B。只写或读取会清空的寄存器请勿勾选核对。")), 13);

        var scanBtn = Allow(Btn("扫描地址", () => RunBus(i2cState, () => LyLinkBusRequest.Scan(I2cClock)),
            "\uE721"), allowed);
        var matrix = new Grid { ColumnSpacing = 3, RowSpacing = 4 };
        int columns = tight ? 8 : 16;
        for (int i = 0; i < columns; i++) matrix.ColumnDefinitions.Add(new());
        for (int i = 0; i < 128 / columns; i++) matrix.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int i = 0; i < 128; i++)
        {
            int id = i;
            if (id is < 8 or > 0x77)
            {
                Add(matrix, Center(Small("·")), i % columns, i / columns);
                continue;
            }
            var cell = new Button
            {
                Padding = new(0), MinWidth = 0, MinHeight = 0, Height = tight ? 21 : 26,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = id.ToString("X2"), FontFamily = new("Consolas"), FontSize = 12, IsEnabled = BusIdle,
                CornerRadius = new(4)
            };
            var tip = $"0x{id:X2}  ·  " + (scan == null ? "未扫描" : scan.Rx.Contains((byte)id) ? "已应答" : "无应答");
            AutomationProperties.SetName(cell, tip);
            ToolTipService.SetToolTip(cell, tip);
            cell.Click += (_, _) =>
            {
                if (!BusIdle) return;
                addr.Text = $"{id:X2}";
                if (i2cState.Real) return;
                if (id is 0x48 or 0x50 or 0x68)
                {
                    width.SelectedIndex = id == 0x50 ? 2 : 1;
                    register.Text = id == 0x68 ? "75" : id == 0x50 ? "0000" : "00";
                    count.Text = id == 0x68 ? "1" : id == 0x50 ? "11" : "2";
                }
            };
            cells.Add(id, cell);
            Add(matrix, cell, i % columns, i / columns);
        }
        Highlight(i2cAddress);
        var scanLabel = scan == null ? "点击地址填入左侧寄存器设置。" :
            $"{scan.Source}  ·  {scan.Time:HH:mm:ss}  ·  {scan.Command.Clock} kHz  ·  {scan.Rx.Length} 个应答";
        var scanPanel = Panel(V(9, Between(T("地址矩阵", 15, true), H(6, Sized(khz, 74), Small("kHz"), scanBtn)),
            Between(Allow(Link("换算 8 位地址", ConvertAddress), BusIdle), H(5, Dot(Green), Small("应答"), Dot(Blue), Small("选中"))),
            matrix, Wrap(scanLabel, 12, scan?.Rx.Length > 0 ? Green : Muted)), 13);
        var inputs = narrow ? V(10, registerPanel, scanPanel) : (FrameworkElement)BusFields((1, registerPanel), (1, scanPanel));
        var layout = V(10, BusHeader(i2cState), inputs, BusResult(i2cState));
        if (!BusRunning) { layout.Children.Add(BusPlanPanel(i2cState)); layout.Children.Add(BusHistory(i2cState)); }
        return layout;
    }
}
