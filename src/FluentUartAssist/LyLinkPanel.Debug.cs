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
            Cols((1, Field("调试器序列号", session?.Hid.Serial ?? "—")),
                 (1, Field("DAP 产品", dap?.Product ?? "—")),
                 (.8, Field("调试器固件", string.IsNullOrWhiteSpace(dap?.Version) ? "—" : dap.Version)),
                 (.75, Field("最大包长", dap == null ? "—" : $"{dap.Size} B")),
                 (-1, V(3, Small("SWD 时钟"), clock))));
        string note = online ? debugNote.Length > 0 ? debugNote : "点击「检测接口」验证调试器和调试接口是否匹配。" :
            "请先在顶部连接 LY-Link。未连接时也可以在「变量追踪」导入 ELF 或运行示例。";
        FrameworkElement Stage(string title, bool ok, string pending) => V(5, Small(title),
            T(ok ? "已确认" : pending, 13, true, ok ? Green : Muted));
        header.Children.Add(Cols((1, Stage("01   USB 连接", online, "请连接")),
            (1, Stage("02   调试接口", dap != null, "请检测")),
            (1, Stage("03   SWD 通信", mcu != null, "待识别")),
            (1, Stage("04   芯片型号", !string.IsNullOrWhiteSpace(mcu?.Model) && mcu.Model != "Cortex-M", "待核对"))));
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
            Wrap("检测接口只查询调试器信息，完成后立即释放。识别目标和追踪会使用 SWD，请先关闭占用调试口的 IDE 或下载工具。", 13),
            Wrap("追踪期间由当前会话独占调试口，停止后自动释放。连接失败时请检查 WinUSB 驱动、目标供电和 SWD 接线。", 13));
        return V(12, Panel(header, 18), Panel(board, 18), Panel(notices, 17));
    }

    private async void ChooseWatch()
    {
        if (busy || disposed || modal || Tracing || imageFile is not { } elf || watches.Count >= 8) return;
        const int pageSize = 150;
        int start = 0;
        var search = new TextBox { PlaceholderText = "搜索名称、地址、类型或节名", MaxLength = 128 };
        AutomationProperties.SetName(search, "搜索 ELF 变量");
        var status = Small("");
        var current = T("", 14, true, Blue);
        var detail = Wrap("", 13);
        var list = new ListView { Height = 190, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(list, "ELF 符号和成员");
        var type = new ComboBox { PlaceholderText = "请选择同宽类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(type, "变量数据类型");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "浏览 ELF 符号", RequestedTheme = ActualTheme,
            PrimaryButtonText = "添加", CloseButtonText = "取消", SecondaryButtonText = "选中并继续"
        };
        var selected = watches.Select(w => w.Symbol.Address).ToHashSet();
        var pending = new List<LyLinkWatchVariable>();
        LyLinkWatchEntry[] items = [];
        LyLinkContainer? parent = null;
        LyLinkWatchScope filter = LyLinkWatchScope.All;
        ValueTypeCode[] types = [];
        var previous = Btn("", () => { }, "\uE76B", "flat", "上一页");
        var next = Btn("", () => { }, "\uE76C", "flat", "下一页");
        var back = Btn("", () => { }, "\uE72B", "link", "返回全部符号");
        var counter = Small("");
        var undo = Link("撤销上次", () => { });
        var scope = Select("符号筛选", ["全部", "全局", "静态", "结构体", "数组", "手选类型"], 0,
            i => { filter = (LyLinkWatchScope)i; parent = null; Filter(); }, 115);
        previous.Click += (_, _) => Show(start - pageSize);
        next.Click += (_, _) => Show(start + pageSize);
        back.Click += (_, _) => { parent = null; Filter(); };
        undo.Click += (_, _) =>
        {
            if (pending.Count == 0) return;
            selected.Remove(pending[^1].Symbol.Address);
            pending.RemoveAt(pending.Count - 1);
            Filter();
        };

        LyLinkWatchEntry? Entry() => list.SelectedIndex >= 0 && start + list.SelectedIndex < items.Length
            ? items[start + list.SelectedIndex] : null;
        LyLinkWatchVariable? Selection() => Entry()?.Symbol is { } symbol &&
            type.SelectedIndex >= 0 && type.SelectedIndex < types.Length
            ? new(symbol, types[type.SelectedIndex]) : null;
        void UpdateButtons()
        {
            bool expand = Entry()?.Group != null;
            bool canAdd = Selection() != null && selected.Count < 8;
            dialog.PrimaryButtonText = pending.Count > 0 ? $"完成 ({pending.Count})" : expand ? "展开" : "添加";
            dialog.IsPrimaryButtonEnabled = expand || pending.Count > 0 || canAdd;
            dialog.IsSecondaryButtonEnabled = canAdd || pending.Count > 0 && expand;
            dialog.SecondaryButtonText = pending.Count == 0 ? "选中并继续" : expand ? "展开" : "再选一项";
        }
        void Pick()
        {
            var entry = Entry();
            type.ItemsSource = null;
            type.IsEnabled = entry?.Symbol != null;
            types = [];
            if (entry?.Symbol is { } s)
            {
                types = LyLinkWatchVariable.Types(s.Size);
                type.ItemsSource = types.Select(t => t.ToString()).ToArray();
                type.SelectedIndex = s.Type is { } inferred ? Array.IndexOf(types, inferred) : -1;
                string offset = s.Container is { } root ? $"  ·  偏移 +0x{s.Address - root.Address:X}" : "";
                detail.Text = $"{s.Name}\n{s.Section}  ·  {(s.IsStatic ? "静态" : "全局")}  ·  {s.Size} B{offset}  ·  " +
                    (s.Type == null ? "请核对类型" : "DWARF 类型");
            }
            else if (entry?.Group is { } group)
                detail.Text = $"{group.Name}  ·  {group.Size:N0} B  ·  {entry.Count:N0} 项可选\n展开可查看成员，也可直接搜索完整名称。";
            else detail.Text = selected.Count == 8 ? "已选满 8 个变量，点「完成」应用。" :
                "当前范围内没有可再添加的变量。";
            UpdateButtons();
        }
        void Show(int offset)
        {
            start = Math.Clamp(offset, 0, Math.Max(0, items.Length - 1) / pageSize * pageSize);
            var rows = items.Skip(start).Take(pageSize).Select(entry => entry.ToString()).ToArray();
            list.ItemsSource = rows;
            list.SelectedIndex = rows.Length > 0 ? 0 : -1;
            if (rows.Length > 0) list.ScrollIntoView(rows[0]);
            status.Text = rows.Length > 0 ? $"{start + 1}–{start + rows.Length} / {items.Length:N0}" : "无匹配项";
            previous.IsEnabled = start > 0;
            next.IsEnabled = start + pageSize < items.Length;
            Pick();
        }
        void Filter()
        {
            items = selected.Count == 8 ? [] : LyLinkWatchCatalog.Browse(elf.Symbols, selected, filter, search.Text, parent);
            current.Text = parent?.Name ?? $"{elf.Symbols.Length:N0} 个可追踪标量";
            back.Visibility = parent == null ? Visibility.Collapsed : Visibility.Visible;
            counter.Text = pending.Count == 0 ? $"当前监控 {watches.Count} / 8" :
                $"已选 {selected.Count} / 8   ·   最近选择 {pending[^1].Symbol.Name}";
            ToolTipService.SetToolTip(counter, string.Join("\n", pending.Select(v => $"{v.Symbol.Name}  ·  {v.Type}")));
            undo.Visibility = pending.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Show(0);
        }
        bool Expand()
        {
            if (Entry()?.Group is not { } group) return false;
            parent = group;
            Filter();
            return true;
        }
        bool Stage()
        {
            if (selected.Count >= 8 || Selection() is not { } variable || !selected.Add(variable.Symbol.Address)) return false;
            pending.Add(variable);
            return true;
        }
        dialog.PrimaryButtonClick += (_, args) =>
        {
            // A batch is explicit: "Finish" applies staged rows only, never an automatically
            // highlighted next row. Single selections still take just one confirmation.
            if (pending.Count == 0 && (Expand() || !Stage())) args.Cancel = true;
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (!Expand() && Stage()) Filter();
        };
        list.DoubleTapped += (_, _) => Expand();
        list.SelectionChanged += (_, _) => Pick();
        type.SelectionChanged += (_, _) => UpdateButtons();
        search.TextChanged += (_, _) => Filter();
        var heading = Between(Cols((-1, back), (1, current)), H(4, status, previous, next));
        var body = V(6, Between(search, Anchor(scope, 8)), heading, list, Rule(),
            Between(detail, Sized(Anchor(type, 7), 139)), Between(counter, undo));
        dialog.Content = Sized(new ScrollViewer { Content = body, MaxHeight = 424 }, 460);
        Filter();
        modal = true;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); return; }
        finally { modal = false; }
        if (pending.Count == 0 || disposed || Tracing || imageFile != elf) return;
        if (samples > 0 && !await ReplaceSamples()) return;
        if (disposed || Tracing || imageFile != elf) return;
        ResetSeries();
        watches.AddRange(pending);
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
