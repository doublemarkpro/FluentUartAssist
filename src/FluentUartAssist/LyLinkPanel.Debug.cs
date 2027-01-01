using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement DebugPage()
    {
        bool available = online && !HardwareBusy && !busy;
        var connection = FlashRunning && flashReal ? Badge("烧录占用", Gold, Bg, true) :
            HardwareBusy ? Badge("追踪占用", Gold, Bg, true) : dap != null ? Live("已匹配 · 已释放") : Badge("未检测", Muted, Bg, true);
        var inspect = Allow(Btn("检测接口", () => InspectDap(false), "\uE72C"), available);
        var identify = Allow(Btn("识别目标", () => InspectDap(true), "\uE721", "blue"), available);
        var icon = Sized(Box(Center(I("\uE950", 22, Blue)), Soft, 0, 10), 47, 47);
        var title = H(13, icon, Middle(V(3, H(9, T("CMSIS-DAP v2", 18, true), connection),
            Small("WinUSB  ·  通过序列号关联当前 LY-Link"))));
        var commands = H(7, inspect, identify);
        var clock = Select("SWD 时钟", ["100 kHz", "500 kHz", "1 MHz", "2 MHz"],
            Array.IndexOf(Speeds, speed), i => speed = Speeds[i], 123);
        clock.IsEnabled = !HardwareBusy && !busy;
        FrameworkElement Field(string key, string value) => V(5, Small(key), Mono(value, 15, Ink));
        var header = V(15, tight ? V(10, title, Left(commands)) : Between(title, commands), Rule(),
            Cols((1, Field("探针序列号", session?.Hid.Serial ?? "—")),
                 (1, Field("DAP 产品", dap?.Product ?? "—")),
                 (.8, Field("探针固件", string.IsNullOrWhiteSpace(dap?.Version) ? "—" : dap.Version)),
                 (.75, Field("最大包长", dap == null ? "—" : $"{dap.Size} B")),
                 (-1, V(3, Small("SWD 时钟"), clock))));
        string note = online ? debugNote.Length > 0 ? debugNote : "点击「检测接口」验证探针和调试接口是否匹配。" :
            "请先在顶部连接 LY-Link。未连接时也可以在「变量追踪」导入 ELF 或运行示例。";
        header.Children.Add(Box(Wrap(note, 13, Ink), Bg, 12));
        var openTrace = Btn("变量追踪", () => { page = 6; Render(); }, "\uE9D9", "link", "前往变量追踪");
        var board = V(14, Between(H(9, T("目标 MCU", 17, true),
            mcu == null ? Badge("未识别", Muted, Bg) : Live(mcu.Model)), openTrace),
            Wrap(online ? RouteName : "未连接", 14, Muted), Rule(),
            Cols((1, Field("DPIDR", mcu == null ? "—" : $"0x{mcu.DpId:X8}")),
                 (1, Field("CPUID", mcu == null ? "—" : $"0x{mcu.CpuId:X8}")),
                 (1, Field("SRAM 起始地址", mcu == null ? "—" : $"0x{mcu.RamStart:X8}")),
                 (.8, Field("SRAM 容量", mcu == null ? "—" : $"{mcu.RamSize:N0} B"))));
        var notices = V(9, H(9, I("\uE946", 16, Blue), T("接口使用说明", 15, true)),
            Wrap("检测接口只查询探针信息，完成后立即释放。识别目标和追踪会使用 SWD，请先关闭占用调试口的 IDE 或下载工具。", 13),
            Wrap("追踪期间由当前会话独占调试口，停止后自动释放。连接失败时请检查 WinUSB 驱动、目标供电和 SWD 接线。", 13));
        return V(12, Panel(header, 18), Panel(board, 18), Panel(notices, 17));
    }

    private async void ChooseWatch()
    {
        if (busy || disposed || modal || Tracing || imageFile is not { } elf || watches.Count >= 8) return;
        var search = new TextBox { PlaceholderText = "按名称或地址搜索", MaxLength = 128 };
        AutomationProperties.SetName(search, "搜索 ELF 变量");
        var status = Small("");
        var list = new ListView { Height = 216, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(list, "可追踪变量");
        var type = new ComboBox { Header = "数据类型", PlaceholderText = "请选择与程序一致的类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        var detail = Small("");
        LyLinkSymbol[] options = [];
        ValueTypeCode[] types = [];
        void Pick()
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= options.Length) return;
            var item = options[list.SelectedIndex];
            types = LyLinkWatchVariable.Types(item.Size);
            type.ItemsSource = types.Select(t => t.ToString()).ToArray();
            type.SelectedIndex = item.Type is { } inferred ? Array.IndexOf(types, inferred) : -1;
            detail.Text = $"{item.Section}  ·  {item.Size} B  ·  {(item.IsStatic ? "静态" : "全局")}  ·  " +
                (type.SelectedIndex < 0 ? "未识别类型，请手动选择" : "已从调试信息识别类型");
        }
        void Filter()
        {
            string text = search.Text.Trim();
            var matches = elf.Symbols.Where(x => !watches.Any(w => w.Symbol.Address == x.Address) &&
                (x.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                $"0x{x.Address:X8}".Contains(text, StringComparison.OrdinalIgnoreCase))).Take(201).ToArray();
            options = matches.Take(200).ToArray();
            list.ItemsSource = options.Select(s => $"0x{s.Address:X8}    {s.Name}").ToArray();
            list.SelectedIndex = options.Length == 0 ? -1 : 0;
            status.Text = matches.Length > options.Length ? "先显示 200 项，输入名称或地址缩小范围" : $"匹配 {options.Length} 个变量";
            type.IsEnabled = options.Length > 0;
            if (options.Length == 0) { type.ItemsSource = null; detail.Text = ""; }
            else Pick();
        }
        list.SelectionChanged += (_, _) => Pick();
        search.TextChanged += (_, _) => Filter();
        Filter();
        var content = Sized(V(8, search, status, list, detail, type), 420);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "添加变量", Content = content,
            PrimaryButtonText = "添加", CloseButtonText = "取消", RequestedTheme = ActualTheme
        };
        void CheckSelection() => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0 && type.SelectedIndex >= 0;
        list.SelectionChanged += (_, _) => CheckSelection();
        type.SelectionChanged += (_, _) => CheckSelection();
        CheckSelection();
        LyLinkWatchVariable? selectedItem = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= options.Length ||
                type.SelectedIndex < 0 || type.SelectedIndex >= types.Length) { args.Cancel = true; return; }
            selectedItem = new(options[list.SelectedIndex], types[type.SelectedIndex]);
        };
        modal = true;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); return; }
        finally { modal = false; }
        if (selectedItem == null || disposed || Tracing || imageFile != elf) return;
        if (samples > 0 && !await ReplaceSamples()) return;
        ResetSeries();
        watches.Add(selectedItem);
        Render();
    }

    private async void RemoveWatch(int channel)
    {
        if (Tracing || disposed || channel >= watches.Count) return;
        if (samples > 0 && !await ReplaceSamples()) return;
        ResetSeries();
        watches.RemoveAt(channel);
        Render();
    }
}
