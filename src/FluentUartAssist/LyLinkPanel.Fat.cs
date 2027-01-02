using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    LyLinkFatImage? fatImage;
    readonly List<LyLinkFatEntry> fatTrail = [];
    string fatPath = "", fatOffset = "", fatFilter = "", fatStatus = "";
    bool fatFirst = true;
    int fatPageIndex;
    bool FatIdle => !disposed && page == 18 && !modal && !busy && !NorRunning;

    static string FatSize(int bytes) => bytes switch
    {
        >= 1048576 => $"{bytes / 1048576d:0.##} MiB",
        >= 1024 => $"{bytes / 1024d:0.##} KiB",
        _ => $"{bytes:N0} B"
    };

    void FatUse(LyLinkFatImage? image, string path = "")
    {
        fileHints = [];
        fatFirst = false;
        fatImage = image;
        fatPath = path;
        fatStatus = fatFilter = "";
        fatPageIndex = 0;
        fatTrail.Clear();
        if (image != null) fatTrail.Add(image.Root);
    }

    async void FatChooseOffset()
    {
        if (!FatIdle) return;
        var box = new TextBox { Header = "相对镜像起点的字节偏移 · HEX", PlaceholderText = "自动识别", Text = fatOffset, MaxLength = 10 };
        if (!await Dialog("打开备份时的卷偏移", Sized(V(12, box,
            Wrap("留空可识别裸卷或单个 FAT 主分区。含引导程序的整片备份可填 0x10000 等卷起点。设置只影响下次打开备份。")), 365), "应用")) return;
        try
        {
            fatOffset = string.IsNullOrWhiteSpace(box.Text) ? "" : $"0x{FirmwareFile.ParseAddress(box.Text):X}";
            error = "";
            Render();
        }
        catch (Exception e) { Warn(e.Message); }
    }

    async void FatOpen()
    {
        if (!FatIdle || XamlRoot == null) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (string ext in new[] { ".bin", ".img", ".fat", ".raw" }) picker.FileTypeFilter.Add(ext);
            if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
            int? offset = fatOffset.Length == 0 ? null : FirmwareFile.ParseAddress(fatOffset);
            error = "";
            fatStatus = "正在核对引导扇区、分配表与目录…";
            Render();
            var bytes = await Task.Run(() => FirmwareFile.ReadLimited(path, LyLinkFatImage.MaxBytes));
            await OpenFatBytes(bytes, path, offset);
        }
        catch (Exception e)
        {
            fatStatus = "";
            error = "未打开新镜像。" + e.Message + (fatImage == null ? "" : " 当前仍显示原镜像。");
        }
        finally { modal = false; Render(); }
    }

    async void FatExport(LyLinkFatImage image, LyLinkFatEntry entry)
    {
        if (!FatIdle || fatImage != image || XamlRoot == null) return;
        modal = true;
        try
        {
            string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext is not (".txt" or ".log" or ".csv" or ".json" or ".dat" or ".bin" or ".bmp" or ".jpg" or ".png"))
                ext = ".bin";
            string stem = Path.GetFileNameWithoutExtension(entry.Name);
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = "FAT-" + (stem.Length is > 0 and <= 100 ? stem : $"File-{entry.FirstCluster}"),
                DefaultFileExtension = ext
            };
            picker.FileTypeChoices.Add($"导出原始文件 · {ext}", [ext]);
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!Path.GetExtension(path).Equals(ext, StringComparison.OrdinalIgnoreCase) || File.Exists(path))
                throw new IOException($"请选择新的 {ext} 文件。已有文件不会被覆盖。");
            fatStatus = "正在写入和回读核对…";
            error = "";
            Render();
            await Task.Run(() => image.ExportNew(entry, path));
            fatStatus = $"已导出并核对 {Path.GetFileName(path)} · {entry.Length:N0} B";
            Log("文件", fatStatus);
        }
        catch (Exception e) { fatStatus = ""; error = "导出失败，请检查目标文件。" + e.Message; }
        finally { modal = false; Render(); }
    }

    static string FatHex(byte[] bytes)
    {
        var text = new StringBuilder();
        for (int i = 0; i < Math.Min(bytes.Length, 256); i += 16)
        {
            text.Append($"{i:X4}  ");
            int end = Math.Min(i + 16, bytes.Length);
            for (int j = i; j < end; j++) text.Append($"{bytes[j]:X2} ");
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }

    static string? FatUtf8(byte[] bytes, bool truncated)
    {
        Span<char> buffer = stackalloc char[1024];
        try
        {
            int count = new UTF8Encoding(false, true).GetDecoder().GetChars(bytes, buffer, !truncated);
            string value = new string(buffer[..count]).TrimStart('\uFEFF');
            return value.Any(c => (char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ? null : value;
        }
        catch (DecoderFallbackException) { return null; }
    }

    async void FatPreview(LyLinkFatImage image, LyLinkFatEntry entry)
    {
        if (!FatIdle || fatImage != image) return;
        try
        {
            byte[] bytes = image.ReadFile(entry, 1024);
            string? text = FatUtf8(bytes, bytes.Length < entry.Length);
            string hex = FatHex(bytes);
            var preview = FlashText(text ?? hex, 12);
            var note = Small("");
            void Display(bool asText)
            {
                preview.Text = bytes.Length == 0 ? "空文件" : asText ? text : hex;
                note.Text = asText ? $"UTF-8 · 前 {bytes.Length:N0} B" : $"HEX · 前 {Math.Min(256, bytes.Length)} B";
            }
            Display(text != null);
            var modes = H(3, Allow(Link("文本", () => Display(true)), text != null), Link("十六进制", () => Display(false)));
            var digest = FlashText("正在计算…", 12);
            async Task Hash()
            {
                try
                {
                    string hash = await Task.Run(() => image.FileSha256(entry));
                    if (!disposed) digest.Text = hash;
                }
                catch (Exception e) { if (!disposed) digest.Text = e.Message; }
            }
            _ = Hash();
            var body = V(9, Wrap(entry.Name, 16, Ink),
                Wrap($"{entry.Length:N0} B   ·   起始簇 {entry.FirstCluster}   ·   {entry.Modified?.ToString("yyyy-MM-dd HH:mm:ss") ?? "时间未知"}", 13),
                Between(note, modes), Box(new ScrollViewer { Content = preview, MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Bg, 10),
                Small("完整文件 SHA-256"), digest, Wrap("另存为新文件并回读核对。未知文件类型默认使用 .bin。", 12));
            if (Path.GetExtension(entry.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp")
                PreviewFatImage(image, entry, body);
            if (await Dialog("文件预览", Sized(new ScrollViewer { Content = body, MaxHeight = 475 }, 396), "导出…")) FatExport(image, entry);
        }
        catch (Exception e) { Warn("文件预览失败。" + e.Message); }
    }

    async void FatUsage(LyLinkFatImage image)
    {
        FrameworkElement LineItem(string label, int bytes) => Between(Small(label), Mono($"{bytes:N0} B", 13));
        await Dialog("空间分布", Sized(V(10,
            LineItem("镜像总长", image.ImageBytes), LineItem("所选卷", image.VolumeBytes),
            LineItem("卷内元数据与尾部余量", image.VolumeBytes - image.Capacity),
            Rule(), LineItem("数据区", image.Capacity), LineItem("文件内容", image.FileBytes),
            LineItem("目录与簇内余量", image.UsedBytes - image.FileBytes - image.UnreferencedBytes),
            LineItem("未引用的已分配簇", image.UnreferencedBytes), LineItem("坏簇", image.BadBytes),
            LineItem("空闲簇", image.FreeBytes),
            Wrap("按 FAT 表逐簇统计。目录和文件占用整簇，文件有效长度通常小于所占空间。未引用簇不会被回收。", 13)), 360));
    }

    FrameworkElement FatSummary(LyLinkFatImage image)
    {
        string source = fatPath.Length == 0 ? "温湿度记录仪 · 示例镜像" : Path.GetFileName(fatPath);
        var name = T(source, 16, true);
        ToolTipService.SetToolTip(name, fatPath.Length == 0 ? "内置示例，不访问设备" : fatPath);
        var title = Cols((-1, Anchor(Badge($"FAT{image.FatBits}"), 0, 0, 10)), (1, name), (-1, Link("空间详情", () => FatUsage(image))));
        var slices = new List<(double, FrameworkElement)>();
        void Slice(int count, string color)
        {
            if (count > 0) slices.Add((count / (double)image.Capacity, new Border { Background = B(color), Height = 9 }));
        }
        Slice(image.UsedBytes, Blue);
        Slice(image.BadBytes, Gold);
        Slice(image.FreeBytes, Line);
        var used = H(7, Dot(Blue), T($"已分配 {FatSize(image.UsedBytes)}", 13, true), Small($"{(double)image.UsedBytes / image.Capacity:P1}"));
        var free = H(7, Dot(Line), T($"空闲 {FatSize(image.FreeBytes)}", 13, true));
        var details = Wrap($"卷起点 0x{image.Offset:X6}    ·    每簇 {FatSize(image.ClusterBytes)}    ·    {image.FolderCount:N0} 个目录    ·    {image.FileCount:N0} 个文件", 12);
        var summary = V(8, title, details, Anchor(Cols(slices.ToArray()), 0, 4, 0, 2), Between(used, free));
        if (image.BadBytes != 0 || image.UnreferencedBytes != 0 || image.InvalidLongNames != 0)
            summary.Children.Add(Wrap($"坏簇 {FatSize(image.BadBytes)}   ·   未引用 {FatSize(image.UnreferencedBytes)}   ·   {image.InvalidLongNames} 项长文件名异常，已使用短名", 12, Gold));
        return Panel(summary);
    }

    FrameworkElement FatDirectory(LyLinkFatImage image)
    {
        const int perPage = 18;
        var folder = fatTrail[^1];
        void MoveTo(int depth, LyLinkFatEntry? entry = null)
        {
            if (!FatIdle || image != fatImage) return;
            fatTrail.RemoveRange(depth, fatTrail.Count - depth);
            if (entry != null) fatTrail.Add(entry);
            fatPageIndex = 0;
            fatFilter = "";
            Render();
        }
        var path = T(fatTrail.Count == 1 ? "根目录" : "/ " + string.Join(" / ", fatTrail.Skip(1).Select(x => x.Name)), 14, true);
        ToolTipService.SetToolTip(path, path.Text);
        var trail = Cols((-1, Anchor(H(3,
            Allow(Btn("", () => MoveTo(1), "\uE80F", "flat", "根目录"), fatTrail.Count > 1),
            Allow(Btn("", () => MoveTo(fatTrail.Count - 1), "\uE74A", "flat", "上一级"), fatTrail.Count > 1)), 0, 0, 6)), (1, path));
        var filter = new TextBox { PlaceholderText = fatEverywhere ? "查找整个卷" : "查找当前目录", Text = fatFilter, Width = tight ? 150 : 205, MaxLength = 255 };
        AutomationProperties.SetName(filter, "按名称查找文件与目录");
        var list = V(5);
        FrameworkElement Columns(FrameworkElement name, FrameworkElement size, FrameworkElement modified, FrameworkElement action) =>
            tight ? Cols((1, name), (-1, Sized(size, 83)), (-1, Sized(action, 62))) :
                    Cols((1, name), (-1, Sized(size, 98)), (-1, Sized(modified, 146)), (-1, Sized(action, 118)));
        void RefreshList()
        {
            bool all = fatEverywhere && fatFilter.Trim().Length != 0;
            var matches = all ? image.Find(fatFilter.Trim()).ToArray() : folder.Children
                .Where(e => e.Name.Contains(fatFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(e => new LyLinkFatHit(e, [])).ToArray();
            int pages = Math.Max(1, (matches.Length + perPage - 1) / perPage);
            fatPageIndex = Math.Clamp(fatPageIndex, 0, pages - 1);
            list.Children.Clear();
            if (matches.Length == 0)
            {
                list.Children.Add(Center(Anchor(Small(folder.Children.Count == 0 ? "空目录" : "此目录没有匹配项"), 0, 24, 0, 24)));
                return;
            }
            list.Children.Add(Columns(Small($"名称 · {matches.Length:N0} 项"), Small("大小"), Small("修改时间"), Small("操作")));
            list.Children.Add(Rule());
            foreach (var match in matches.Skip(fatPageIndex * perPage).Take(perPage))
            {
                var entry = match.Entry;
                bool directory = entry.IsDirectory;
                void Open()
                {
                    if (directory && all && FatIdle && image == fatImage)
                    {
                        fatTrail.Clear(); fatTrail.AddRange(match.Folders);
                        MoveTo(fatTrail.Count, entry);
                    }
                    else if (directory) MoveTo(fatTrail.Count, entry);
                    else FatPreview(image, entry);
                }
                var file = T(all ? match.Path : entry.Name, 13, directory);
                ToolTipService.SetToolTip(file, file.Text);
                var label = Cols((-1, Anchor(I(directory ? "\uE8B7" : "\uE8A5", 16, directory ? Gold : Blue), 0, 0, 9)), (1, Anchor(file, 0, 0, 9)));
                label.DoubleTapped += (_, _) => Open();
                var actions = H(2, Link(directory ? "打开" : "预览", Open));
                if (!tight && !directory) actions.Children.Add(Link("导出", () => FatExport(image, entry)));
                list.Children.Add(Columns(label, Small(directory ? "目录" : FatSize(entry.Length)),
                    Small(entry.Modified?.ToString("yyyy-MM-dd HH:mm") ?? "—"), actions));
            }
            if (pages > 1)
            {
                void Jump(int by) { fatPageIndex += by; RefreshList(); }
                list.Children.Add(Rule());
                list.Children.Add(Between(Small($"第 {fatPageIndex + 1} / {pages} 页"),
                    H(6, Allow(Btn("上一页", () => Jump(-1)), fatPageIndex > 0), Allow(Btn("下一页", () => Jump(1)), fatPageIndex + 1 < pages))));
            }
        }
        filter.TextChanged += (_, _) =>
        {
            if (!FatIdle || image != fatImage || folder != fatTrail[^1]) return;
            fatFilter = filter.Text;
            fatPageIndex = 0;
            RefreshList();
        };
        RefreshList();
        var scope = Segments(["此处", "全卷"], fatEverywhere ? 1 : 0, i => { fatEverywhere = i == 1; fatPageIndex = 0; Render(); });
        return Panel(V(11, Between(trail, H(7, scope, filter)), list));
    }

    private FrameworkElement FatPage()
    {
        if (fatFirst) FatUse(LyLinkFatImage.Example());
        if (norStop is { } stop)
        {
            var bar = new ProgressBar { Maximum = 100, Height = 6 };
            var note = Small("");
            refresh.Add(() =>
            {
                int total = Volatile.Read(ref norTotal), done = Volatile.Read(ref norProgress);
                bar.IsIndeterminate = total == 0;
                bar.Value = total == 0 ? 0 : done * 100d / total;
                note.Text = total == 0 || total == done ? fatStatus : $"只读扫描  ·  {FatSize(done)} / {FatSize(total)}";
            });
            return Panel(V(10, T("读取外部存储", 16, true), bar, Between(note, Btn("停止", () => norStop?.Cancel(), "", "red"))));
        }
        var actions = H(7,
            Allow(Btn("扫描芯片", FatScan), FatIdle && online),
            Allow(Btn("打开备份", FatOpen, "\uE8E5", "blue"), !modal),
            Allow(Btn("示例", () => { if (FatIdle) { FatUse(LyLinkFatImage.Example()); error = ""; Render(); } }), !modal),
            Allow(Btn(fatOffset == "" ? "自动定位" : $"偏移 {fatOffset}", FatChooseOffset), !modal),
            Allow(Btn("", () => { if (FatIdle) { FatUse(null); error = ""; Render(); } }, "\uE711", "flat", "关闭镜像"), (fatImage != null || fileHints.Length > 0) && !modal));
        var title = H(9, T("SPI Flash 文件浏览", 16, true), Badge(fatPath.Length == 0 && fatImage != null ? "示例 · 只读" : fatPath.StartsWith("芯片快照") ? "设备 · 只读" : "本地 · 只读", Green, Bg, true));
        var pageBody = V(11, tight || narrow ? V(9, title, actions) : Between(title, actions));
        if (fatStatus.Length > 0) pageBody.Children.Add(Wrap(fatStatus, 13, Blue));
        if (fatImage is { } image)
        {
            pageBody.Children.Add(FatSummary(image));
            pageBody.Children.Add(FatDirectory(image));
        }
        else if (fileHints.Length > 0)
        {
            var hints = V(9, Wrap("地址指向名称文本。未验证目录结构或文件内容，请勿当作已恢复文件。", 13, Gold));
            foreach (var item in fileHints) hints.Children.Add(V(5, T($"0x{item.Address:X8}    {item.Text}", 13, true), FlashText(item.Hex, 12)));
            pageBody.Children.Add(Panel(new ScrollViewer { MaxHeight = 425, Content = hints }));
        }
        else pageBody.Children.Add(Panel(Center(V(12, Center(I("\uE8B7", 38, Blue)), Center(T("打开 FAT 镜像", 18, true)),
            Wrap("选择 SPI Flash 备份或查看示例。读取仅在内存中进行。", 13))), 36));
        pageBody.Children.Add(Wrap("支持 FAT12 / FAT16 / FAT32，最大 64 MiB。打开包含完整卷的本地备份即可，无需连接设备。", 12));
        return pageBody;
    }
}
