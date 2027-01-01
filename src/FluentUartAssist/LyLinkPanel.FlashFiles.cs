using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private readonly List<LyLinkFlashImage> flashFiles = [];
    // Only user selections have disk paths. Keep them in memory and out of the event log.
    private readonly List<string> flashPaths = [];
    private string flashReloadNote = "";
    private bool flashStale;
    private bool FlashIdle => !busy && !Tracing && !FlashRunning && !modal && !disposed;
    internal bool CanDropFirmware => page == 7 && FlashIdle;
    private static bool IsBin(LyLinkFlashImage image) => image.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
    private static string Bounds(int address, int end) => $"0x{address:X8} – 0x{end - 1:X8}";
    private static string FlashSummary(LyLinkFlashImage file) =>
        $"{file.Blocks.Length} 段 · {FlashSize(file.Blocks.Sum(b => b.Data.Length))}";

    private void PlanFlash()
    {
        ResetFlashStatus();
        flashIssue = "";
        flashPlan = null;
        if (flashFiles.Count != 0)
        {
            try { flashPlan = LyLinkFlashImage.Plan(flashChip, flashFiles); }
            catch (InvalidDataException ex) { flashIssue = ex.Message; }
        }
        Render();
    }

    private void SelectFlashMode(bool real)
    {
        if (!FlashIdle || flashReal == real) return;
        flashReal = real;
        if (real && flashExample) { flashFiles.Clear(); flashExample = false; }
        PlanFlash();
    }

    private void ChangeFlashChip(int index)
    {
        if (!FlashIdle) { Render(); return; }
        if (index == (int)flashChip) return;
        flashChip = (LyLinkFlashChip)index;
        flashMemory = null;
        PlanFlash();
    }

    private void RemoveFlash(int index)
    {
        if (!FlashIdle) return;
        flashFiles.RemoveAt(index);
        if (!flashExample) flashPaths.RemoveAt(index);
        if (flashFiles.Count == 0) flashExample = flashStale = false;
        flashReloadNote = "";
        error = "";
        PlanFlash();
    }

    private async void ClearFlash()
    {
        if (!FlashIdle || flashFiles.Count == 0) return;
        if (!flashExample && flashFiles.Count > 1 && !await Dialog("清空固件列表",
            Wrap($"将移除当前 {flashFiles.Count} 个文件及其地址设置。磁盘文件和目标 Flash 保持不变。"), "清空列表")) return;
        flashFiles.Clear();
        flashPaths.Clear();
        flashExample = flashStale = false;
        flashReloadNote = "";
        error = "";
        PlanFlash();
    }

    private async void SetFlashBase(int index)
    {
        if (!FlashIdle || flashExample || XamlRoot == null) return;
        var file = flashFiles[index];
        if (!IsBin(file)) return;
        var input = new TextBox
        {
            Text = $"0x{file.Blocks[0].Address:X8}", Header = "写入起始地址（十六进制）",
            FontFamily = new("Consolas"), MaxLength = 32
        };
        var note = Wrap("", 13);
        var body = V(10, Wrap(file.Name, 15, Ink), Small($"{flashChip}   ·   {FlashSummary(file)}"), input, note);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "设置 BIN 基址", RequestedTheme = ActualTheme, Content = Sized(body, 380),
            CloseButtonText = "取消", PrimaryButtonText = "应用", DefaultButton = ContentDialogButton.Primary
        };
        LyLinkFlashImage? candidate = null;
        void Preview()
        {
            dialog.IsPrimaryButtonEnabled = false;
            candidate = null;
            try
            {
                var image = file.WithBinAddress(input.Text);
                var block = image.Blocks[0];
                if (block.End > LyLinkFlashImage.FlashBase + LyLinkFlashPlan.CapacityOf(flashChip))
                    throw new InvalidDataException($"文件末地址 0x{block.End - 1:X8} 超出 {flashChip} 的 Flash。");
                for (int i = 0; i < flashFiles.Count; i++)
                {
                    if (index == i) continue;
                    var other = flashFiles[i];
                    if (other.Blocks.Any(b => block.Address < b.End && b.Address < block.End))
                        throw new InvalidDataException($"与 #{i + 1} {other.Name} 的数据重叠，请调整基址。");
                }
                note.Text = $"写入范围   {Bounds(block.Address, block.End)}";
                note.Foreground = B(Green);
                candidate = image;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (InvalidDataException ex) { note.Text = ex.Message; note.Foreground = B(Red); }
        }
        input.TextChanging += (_, _) => Preview();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            // Re-read the field even if Enter immediately followed the final keystroke.
            Preview();
            args.Cancel = candidate == null;
        };
        dialog.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        Preview();
        modal = true;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || candidate == null || disposed) return;
            flashFiles[index] = candidate;
            error = "";
            PlanFlash();
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
    }

    private async void ImportFlash()
    {
        if (!FlashIdle || XamlRoot == null) return;
        string[] paths = [];
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (var ext in new[] { ".bin", ".hex", ".ihex", ".elf", ".axf" }) picker.FileTypeFilter.Add(ext);
            var picked = await picker.PickMultipleFilesAsync();
            if (picked != null) paths = picked.Select(f => f.Path).ToArray();
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
        if (paths.Length > 0 && !disposed) await LoadFlash(paths);
    }

    internal Task LoadFlash(string[] paths) => ReadFlashFiles(paths, false);

    private async void ReloadFlash()
    {
        if (!CanDropFirmware || flashExample || flashPaths.Count == 0) return;
        await ReadFlashFiles(flashPaths.ToArray(), true);
    }

    private async Task ReadFlashFiles(string[] paths, bool reload)
    {
        if (!CanDropFirmware) return;
        int keep = flashExample || reload ? 0 : flashFiles.Count;
        if (paths.Length < 1 || paths.Length > LyLinkFlashImage.MaxFiles - keep)
        {
            Warn($"一次任务最多可放入 {LyLinkFlashImage.MaxFiles} 个固件。当前列表未改变。");
            return;
        }
        busy = true;
        error = "";
        flashReloadNote = "";
        hint = reload ? "正在从磁盘重新读取固件…" : $"正在解析 {paths.Length} 个固件…";
        Render();
        try
        {
            var previous = reload ? flashFiles.ToArray() : [];
            // Parse an entire batch before touching the selection. Never guess a free BIN
            // address or advance it after the previous file; overlaps must be resolved explicitly.
            var images = await Task.Run(() => paths.Select((path, i) =>
            {
                string address = reload ? $"0x{previous[i].Blocks[0].Address:X8}" : "0x08000000";
                try { return LyLinkFlashImage.Load(path, address); }
                catch (Exception ex) { throw new InvalidDataException($"{Path.GetFileName(path)} · {ex.Message}", ex); }
            }).ToArray());
            if (disposed) return;
            if (flashExample || reload) flashFiles.Clear();
            flashExample = false;
            if (!reload) flashPaths.AddRange(paths);
            flashFiles.AddRange(images);
            foreach (var image in images) Log("烧录", $"导入 {image.Name} · SHA-256 {image.Digest[..12]}");
            if (reload)
            {
                int changed = images.Where((f, i) => f.Digest != previous[i].Digest).Count();
                flashStale = false;
                flashReloadNote = changed == 0 ? "已重载，全部固件与上次一致。" : $"已重载，{changed} 个固件内容变化，请重新核对地址。";
            }
        }
        catch (Exception ex)
        {
            if (!disposed)
            {
                if (reload) flashStale = true;
                error = (reload ? "重载失败，仍是旧数据，请重新加载或移除相关文件。" : "本批固件未添加，列表保持原样。") + ex.Message;
                Log("提示", error);
            }
        }
        finally { busy = false; hint = ""; if (!disposed) PlanFlash(); }
    }

    private void FlashExample()
    {
        if (!FlashIdle || flashReal || (!flashExample && flashFiles.Count > 0)) return;
        flashExample = true;
        flashFiles.Clear();
        error = "";
        // These three images are for in-memory simulation only. Never expose them to a device.
        var random = new Random(235);
        void Demo(string name, string address, int bytes)
        {
            var data = new byte[bytes];
            random.NextBytes(data);
            flashFiles.Add(LyLinkFlashImage.Parse(name, data, address));
        }
        Demo("Bootloader.bin", "0x08000000", 12 * 1024);
        Demo("Application.bin", "0x08008000", 85 * 1024);
        Demo("Config.bin", "0x08030000", 768);
        PlanFlash();
        StartFlash(false);
    }

    private static string SectorRanges(LyLinkFlashPlan plan) =>
        string.Join("\n", plan.Ranges.Select(r => Bounds(r.Address, r.End)));

    private static string ImageRanges(LyLinkFlashImage image) => string.Join("\n",
        image.Blocks.Select(b => $"{Bounds(b.Address, b.End)}    {b.Data.Length:N0} B"));

    private TextBlock FlashText(string value, double size = 13)
    {
        var text = Wrap(value, size, Ink);
        text.FontFamily = new("Consolas");
        text.IsTextSelectionEnabled = true;
        return text;
    }

    private async void ShowFlashRanges(int? selectedFile = null)
    {
        var body = V(9);
        if (selectedFile == null && flashPlan is { } plan)
        {
            if (flashFiles.Count > 1)
            {
                body.Children.Add(T("组合镜像 SHA-256", 13, true));
                body.Children.Add(FlashText(plan.Image.Digest));
            }
            body.Children.Add(T($"烧录时实际擦除 · {plan.Sectors.Length} 个{FlashUnit} · {FlashSize(plan.EraseBytes)}", 14, true));
            body.Children.Add(FlashText(string.Join("\n", plan.Ranges.Select(r =>
                $"{Bounds(r.Address, r.End)}\n{FlashUnit} {r.FirstIndex}" +
                (r.FirstIndex == r.LastIndex ? "" : $"–{r.LastIndex}") +
                $"   数据 {FlashSize(r.DataBytes)}   保留 {FlashSize(r.PreserveBytes)}"))));
        }
        for (int i = 0; i < flashFiles.Count; i++)
        {
            if (selectedFile.HasValue && selectedFile != i) continue;
            var file = flashFiles[i];
            if (body.Children.Count > 0) body.Children.Add(Rule());
            body.Children.Add(Wrap($"#{i + 1}   {file.Name}", 15, Ink));
            if (!flashExample) body.Children.Add(FlashText(flashPaths[i], 12));
            body.Children.Add(Small($"{FlashSummary(file)}    ·    文件 SHA-256"));
            body.Children.Add(FlashText(file.Digest));
            body.Children.Add(FlashText(ImageRanges(file)));
        }
        await Dialog(selectedFile.HasValue ? "固件详情" : "地址详情",
            Sized(new ScrollViewer { Content = body, MaxHeight = 420 }, 420));
    }
}
