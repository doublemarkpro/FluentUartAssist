using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    void UndoJob()
    {
        if (jobUndo.Count == 0 || modal) return;
        job = jobUndo[^1]; jobUndo.RemoveAt(jobUndo.Count - 1);
        jobStatus = "已撤销，请核对后重新导出"; error = ""; Render();
    }

    void EnableJobDrop(StackPanel editor, LyLinkJob current)
    {
        editor.AllowDrop = true;
        editor.DragOver += (_, e) =>
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems) && !modal)
                e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
        };
        editor.Drop += async (_, e) =>
        {
            e.Handled = true;
            if (!e.DataView.Contains(StandardDataFormats.StorageItems) || modal) return;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                if (page != 9 || current != job || disposed || modal) return;
                if (items.Count != 1 || items[0] is not Windows.Storage.StorageFile file)
                { Warn("请一次拖入一个固件文件。"); return; }
                AddJobData(file.Path, -1);
            }
            catch (Exception ex) { Warn(ex.Message); }
        };
    }

    FrameworkElement JobMap(LyLinkJob current)
    {
        var parts = new List<(double, FrameworkElement)>();
        long pos = current.Base;
        void AddSlice(long n, string color, string text)
        {
            if (n <= 0) return;
            var slice = new Border { Height = 14, Background = B(color), MinWidth = 2 };
            ToolTipService.SetToolTip(slice, $"{text}  ·  0x{pos:X8} — 0x{pos+n-1:X8}  ·  {n:N0} B");
            parts.Add((n / (double)current.Capacity, slice)); pos += n;
        }
        foreach (var region in current.Regions.OrderBy(r => r.Address))
        {
            AddSlice(region.Address - pos, Line, "未分配");
            int number = Array.IndexOf(current.Regions, region) + 1;
            AddSlice(region.Data.Length, number % 2 == 0 ? Green : Blue, $"分区 {number}");
        }
        AddSlice((long)current.Base + current.Capacity - pos, Line, "未分配");
        return V(6, Between(Small($"Flash 已占 {current.Regions.Sum(r => r.Data.Length):N0} B"),
            Small($"工程 {current.PackageBytes:N0} / {LyLinkJob.MaxLength:N0} B")),
            Cols(parts.ToArray()), Wrap("按算法容量绘制，灰色为空白。可拖入单个 BIN、HEX、ELF 或 UF2。", 12));
    }

    async void JobRegion(LyLinkJob current, int i)
    {
        if (job != current || modal) return;
        var block = current.Regions[i];
        var input = McuAddressInput("分区起始地址 · HEX", block.Address);
        input.IsReadOnly = !current.Editable;
        int n = Math.Min(32, block.Data.Length);
        var body = V(8, input, Small("开头字节"), FlashText(Convert.ToHexString(block.Data[..n])),
            Small("结尾字节"), FlashText(Convert.ToHexString(block.Data[^n..])),
            Wrap("修改基址只移动分区，序列号的绝对地址不会改变。请确认固件支持新的位置。", 13, Gold));
        if (!await Dialog($"分区 {i + 1}  ·  {block.Data.Length:N0} B", Sized(body, 385), current.Editable ? "应用" : "关闭")
            || !current.Editable || job != current) return;
        try
        {
            var next = current.Regions.ToArray();
            next[i] = block with { Address = FirmwareFile.ParseAddress(input.Text) };
            if (next[i].Address == block.Address) return;
            UpdateJob(current with { Regions = next });
            Render();
        }
        catch (Exception e) { Warn(e.Message); }
    }

    void JobAlgorithmActions(StackPanel editor)
    {
        var tools = H(5, Link("检查 FLM / UF2", InspectJobFile), Link("从算法新建", ChooseJobAlgorithm));
        if (job is { Editable: true } current)
            tools.Children.Add(Link("留用算法", async () =>
            {
                if (!await Dialog("本窗口留用算法", Sized(V(10, Wrap(current.Algorithm, 15, Ink),
                    FlashText(current.AlgorithmSha256, 12),
                    Wrap("请核对上方 SHA-256 和来源。只在当前窗口留用芯片算法，不保留固件、序列号或计数。算法将在目标芯片上运行。", 13, Gold)), 385), "已核对来源")) return;
                jobAlgorithms.RemoveAll(a => a.AlgorithmSha256 == current.AlgorithmSha256 && a.Algorithm == current.Algorithm);
                jobAlgorithms.Insert(0, current.NewProject());
                if (jobAlgorithms.Count > 8) jobAlgorithms.RemoveAt(8);
                jobStatus = "已留用算法，可在本窗口新建工程"; Render();
            }));
        editor.Children.Add(Left(tools));
    }

    async void ChooseJobAlgorithm()
    {
        if (jobAlgorithms.Count == 0) { Warn("请先导入可信工程并点击「留用算法」。原始 FLM 目前只可检查。"); return; }
        int index = 0;
        var list = Select("留用算法", jobAlgorithms.Select(a => $"{a.Algorithm} · {a.AlgorithmSha256[..12]}").ToArray(), 0, i => index = i, 356);
        if (!await Dialog("从已核对的算法新建", Sized(V(12, list, Wrap("将替换当前工程并清空撤销历史。请选择与实际芯片相符的算法。")), 360), "新建")) return;
        job = jobAlgorithms[index].NewProject();
        jobSource = ""; jobStatus = "空白工程，尚未导出"; jobUndo.Clear(); jobQuery = job.Algorithm; jobOffset = 0;
        error = ""; Render();
    }

    async void InspectJobFile()
    {
        if (modal || XamlRoot == null) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".flm"); picker.FileTypeFilter.Add(".uf2");
            if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
            var summary = await Task.Run(() =>
            {
                byte[] data = FirmwareFile.ReadLimited(path, 8 << 20);
                if (path.EndsWith(".flm", StringComparison.OrdinalIgnoreCase))
                {
                    var info = LyLinkFlmInfo.Parse(data);
                    return $"{info.Name}\n起点 0x{info.Base:X8}  ·  容量 {info.Capacity:N0} B\n页大小 {info.PageSize:N0} B\nSHA-256\n{info.Sha256}";
                }
                var blocks = LyLinkJobImage.ParseUf2(data, out uint? family);
                return $"UF2  ·  芯片系列 {(family.HasValue ? $"0x{family:X8}" : "未指定")}\n" +
                    string.Join("\n", blocks.Select((b, i) => $"{i + 1}  ·  {b}")) + $"\n共 {blocks.Sum(b => b.Data.Length):N0} B";
            });
            modal = false;
            if (!disposed) await Dialog("只读检查", Sized(V(12, Wrap(Path.GetFileName(path), 14, Ink),
                FlashText(summary), Wrap("未执行也未修改工程。型号匹配的 UF2 可通过「添加固件」导入。", 13, Gold)), 405));
        }
        catch (Exception e) { Warn(e.Message); }
        finally { modal = false; }
    }

    async void JobSerialLab()
    {
        if (job is not { } current) return;
        int width = 2, order = 0, delta = 3;
        var initial = new TextBox { Header = "首件数值", Text = (current.A?.Initial ?? 1).ToString() };
        var quantity = new TextBox { Header = "预计数量", Text = (current.RunLimit > 0 ? current.RunLimit : 100).ToString() };
        var result = Wrap("", 14, Ink);
        void Show()
        {
            try
            {
                var preview = LyLinkSerialPreview.Create(uint.Parse(initial.Text), delta - 2, 8 << width, order != 0, uint.Parse(quantity.Text));
                result.Text = $"首件  {preview.First}\n末件  {preview.Last}\n" + (preview.OverflowAt is long at ? $"第 {at:N0} 件将超出范围" : "每件数值相同");
                result.Foreground = B(preview.Last == "超出范围" ? Red : Ink);
            }
            catch (Exception) { result.Text = "请填写有效数量和位宽范围内的整数。"; result.Foreground = B(Red); }
        }
        initial.TextChanged += (_, _) => Show(); quantity.TextChanged += (_, _) => Show();
        var bits = Select("位宽", ["8 位", "16 位", "32 位"], width, i => { width = i; Show(); }, 100);
        var endian = Select("字节序", ["小端", "大端"], order, i => { order = i; Show(); }, 100);
        var step = Select("步长", ["−2", "−1", "固定", "+1", "+2"], delta, i => { delta = i; Show(); }, 100);
        void Load(LyLinkJobSerial? sn)
        {
            if (sn == null || !current.Editable) return;
            initial.Text = sn.Initial.ToString();
            if (sn.Step is >= -2 and <= 2) step.SelectedIndex = sn.Step + 2;
            Show();
        }
        Show();
        int erase = 0, reset = 0, rate = 5;
        var modes = Wrap("", 12);
        void Strategy()
        {
            string summary = erase == 0 ? "仅擦除相关扇区，注意同区未覆盖的数据。" : "整片擦除将同时清除所有分区之外的数据。";
            modes.Text = summary + (erase != 0 || reset != 0 || rate != 5 || !current.Editable ?
                " 此组合仅供预演，无法导出。" : " 与当前工程策略一致。");
        }
        var erasePick = Select("预演擦除", ["按扇区", "整片擦除"], erase, i => { erase = i; Strategy(); }, 103);
        var resetPick = Select("预演复位", ["软件复位", "内核复位", "保持停机"], reset, i => { reset = i; Strategy(); }, 113);
        var clockPick = Select("预演时钟", ["100 kHz", "250 kHz", "500 kHz", "1 MHz", "2 MHz", "4 MHz", "8 MHz"], rate, i => { rate = i; Strategy(); }, 102);
        Strategy();
        var settings = V(10, H(8, bits, endian, step),
            Cols((1, initial), (1, Anchor(quantity, 10))), H(8, Allow(Link("读取 A 起始值", () => Load(current.A)), current.A != null && current.Editable),
                Allow(Link("读取 B 起始值", () => Load(current.B)), current.B != null && current.Editable)), Box(result, Soft, 12),
            Wrap("预演按连续成功计算。实际中断或失败也可能占用序号。仅支持导出 32 位小端固定或递增 1 的配置。", 13, Gold),
            Rule(), T("预演烧录策略", 14, true), H(6, erasePick, resetPick, clockPick), modes,
            Wrap("当前工程  ·  " + current.Mode, 12, Gold));
        await Dialog("生产预演 · 不修改工程", Sized(new ScrollViewer { MaxHeight = 430, Content = settings }, 382));
    }
}
