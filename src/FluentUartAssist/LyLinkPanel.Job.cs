using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    LyLinkJob? job;
    string jobSource = "", jobStatus = "", jobQuery = "STM32F103RC";
    int jobOffset;
    readonly List<LyLinkJob> jobUndo = [];
    readonly List<LyLinkJob> jobAlgorithms = [];

    async void OpenJob(bool create)
    {
        if (modal || disposed || XamlRoot == null) return;
        if (job != null && !await Dialog("替换当前工程", Wrap("未导出的编辑会丢失。磁盘上的原件保持不变。"), "继续选择")) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".lylink");
            if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
            var parsed = await Task.Run(() => LyLinkOfflinePackage.Load(path).Job);
            if (create && !parsed.Editable) throw new InvalidDataException(parsed.Mode);
            if (disposed) return;
            jobUndo.Clear();
            job = create ? parsed.NewProject() : parsed;
            jobSource = path; jobStatus = create ? "已提取算法，原有分区和生产参数均已清空" : "已核对文件长度和 CRC32";
            jobQuery = parsed.Algorithm; jobOffset = 0; error = "";
        }
        catch (Exception e) { Warn(e.Message); }
        finally { modal = false; Render(); }
    }

    void UpdateJob(LyLinkJob next, bool allowEmpty = false)
    {
        if ((!allowEmpty || next.RegionCount > 0) && next.Problem() is string problem) throw new InvalidDataException(problem);
        if (job != null)
        {
            jobUndo.Add(job);
            if (jobUndo.Count > 12) jobUndo.RemoveAt(0);
        }
        job = next; error = ""; jobStatus = "有更改，尚未导出";
    }

    void AddJobData() => AddJobData(null, -1);

    async void AddJobData(string? dropped, int index)
    {
        if (job is not { Editable: true } current || modal || disposed || XamlRoot == null) return;
        modal = true;
        try
        {
            string? path = dropped;
            if (path == null)
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                foreach (string ext in new[] { ".bin", ".hex", ".ihex", ".elf", ".axf", ".uf2" }) picker.FileTypeFilter.Add(ext);
                if (await picker.PickSingleFileAsync() is not { Path: string picked } || disposed) return;
                path = picked;
            }
            string address = $"0x{(index < 0 ? current.Base : (uint)current.Regions[index].Address):X8}";
            if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            {
                var input = new TextBox { Header = "BIN 起始地址 · HEX", Text = address };
                modal = false;
                if (!await Dialog("添加分区", Sized(V(10, Wrap(Path.GetFileName(path)), input,
                    Wrap("请按固件链接地址填写，并单独核对芯片实际容量。")), 340), "添加")) return;
                modal = true; address = input.Text;
            }
            var regions = await Task.Run(() => LyLinkJobImage.Load(path, address, current));
            if (disposed || job != current) return;
            if (path.EndsWith(".uf2", StringComparison.OrdinalIgnoreCase))
            {
                modal = false;
                if (!await Dialog("确认 UF2 目标与容量", Sized(V(9, Wrap($"{current.Algorithm}  ·  上限 {current.EffectiveCapacity:N0} B"),
                    FlashText(string.Join("\n", regions.Select(r => r.ToString()))),
                    Wrap("系列标识已匹配。请确认开发板、运行环境和实际容量完全相符。可先在生产参数中缩小使用范围。", 13, Gold)), 390), "确认添加")
                    || job != current || disposed) return;
                modal = true;
            }
            var list = current.Regions.ToList();
            if (index >= 0) { list.RemoveAt(index); list.InsertRange(index, regions); }
            else list.AddRange(regions);
            UpdateJob(current with { Regions = [.. list] });
        }
        catch (Exception e) { Warn(e.Message); }
        finally { modal = false; Render(); }
    }

    async void JobSettings()
    {
        if (job is not { Editable: true } current) return;
        var name = new TextBox { Header = "工程名 · 最多 31 个 UTF-8 字节", Text = current.Name };
        var limit = new TextBox { Header = "执行上限 · 0 表示不限次", Text = current.RunLimit.ToString() };
        var capacity = new TextBox { Header = "开发板实际容量 · 字节", Text = current.EffectiveCapacity.ToString() };
        if (!await Dialog("生产参数", Sized(V(10, name, limit, capacity,
            Wrap($"算法上限 {current.Capacity:N0} B。仅用于本次编辑检查，导出文件不会更改算法容量。", 12), Wrap(current.Mode)), 358), "应用")) return;
        if (!uint.TryParse(capacity.Text, out uint bytes) || bytes == 0 || bytes > current.Capacity)
        { Warn("请填写不超过算法上限的开发板容量。"); return; }
        if (!uint.TryParse(limit.Text, out var count)) { Warn("请输入有效的无符号整数。"); return; }
        try
        {
            var next = current with { Name = name.Text.Trim(), RunLimit = count, BoardCapacity = bytes };
            if (next.Name.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(next.Name) > 31)
                throw new InvalidDataException("请检查工程名长度。");
            UpdateJob(next, true);
            Render();
        }
        catch (Exception e) { Warn(e.Message); }
    }

    async void JobSerial(bool second)
    {
        if (job is not { Editable: true } current) return;
        var sn = second ? current.B : current.A;
        var active = new CheckBox { Content = "写入 32 位小端序列号", IsChecked = true };
        var addr = new TextBox { Header = "写入位置 · HEX", Text = sn == null ? "" : $"0x{sn.Address:X8}" };
        var initial = new TextBox { Header = "起始值 · 十进制", Text = (sn?.Initial ?? 1).ToString() };
        int step = sn?.Step ?? (second ? 0 : 1);
        var select = Fill(Select("序列号步长", ["固定值", "每次递增 1"], step, i => step = i));
        var preview = Wrap("", 12, Blue);
        void CheckNumber()
        {
            try
            {
                var first = LyLinkSerialPreview.Create(uint.Parse(initial.Text), step, 32, false, Math.Max(1u, current.RunLimit));
                preview.Text = "首件  " + first.First + (current.RunLimit == 0 ?
                    (first.OverflowAt is long n ? $"  ·  第 {n:N0} 件溢出" : "  ·  固定") : $"  ·  末件 {first.Last}");
            }
            catch (Exception) { preview.Text = "请填写 0 到 4294967295 的整数。"; }
        }
        initial.TextChanged += (_, _) => CheckNumber();
        select.SelectionChanged += (_, _) => CheckNumber();
        CheckNumber();
        if (!await Dialog("序列号 " + (second ? "B" : "A"), Sized(V(9, active, addr, initial, select, preview,
            Wrap("地址按 4 字节对齐。固件内需预留 FF，固件外请备份同扇区数据。取消勾选可关闭。")), 352), "应用")) return;
        try
        {
            LyLinkJobSerial? value = active.IsChecked == true
                ? new((uint)FirmwareFile.ParseAddress(addr.Text), uint.Parse(initial.Text), step) : null;
            UpdateJob(second ? current with { B = value } : current with { A = value });
            Render();
        }
        catch (Exception e) { Warn(e.Message); }
    }

    async void ExportJob()
    {
        if (job is not { CanDeploy: true } current || modal || disposed || XamlRoot == null) return;
        if (!await Dialog("核对待导出的工程", Sized(V(12, Wrap(current.Summary, 14, Ink),
            Wrap("请再次核对目标容量和模板来源。仅另存到本地硬盘，部署请使用「离线烧录」。", 13, Gold)), 416), "另存为")) return;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"LY-Link-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".lylink" };
            picker.FileTypeChoices.Add("离线工程", [".lylink"]);
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".lylink", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed ||
                Path.GetFullPath(path).Equals(Path.GetFullPath(jobSource), StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择本地硬盘上的新 .lylink 文件，保留原始模板。");
            await Task.Run(() =>
            {
                var data = current.Export();
                if (!LyLinkJob.Parse(data).Export().SequenceEqual(data)) throw new InvalidDataException("导出自检失败。");
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(data); file.Flush(true);
            });
            jobStatus = $"已导出 {Path.GetFileName(path)}"; error = ""; Log("工程", jobStatus);
        }
        catch (Exception e) { Warn(e.Message); }
        finally { modal = false; Render(); }
    }
}
