using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    FrameworkElement OfflineJobPage()
    {
        var actions = H(7, Btn("从模板新建", () => OpenJob(true), "\uE710"),
            Btn("导入工程", () => OpenJob(false), "\uE8E5", "blue"));
        var intro = Between(H(9, T("离线工程", 18, true), Badge("LYJ1  ·  v3")), actions);
        var editor = V(13, intro, Rule());
        JobAlgorithmActions(editor);
        if (job is not { } current)
        {
            editor.Children.Add(Box(V(8, T("使用可信工程中的芯片算法", 16, true, Blue),
                Wrap("从官网生成的 .lylink 文件提取算法，新建空白工程，或直接导入已有工程继续编辑。", 14, Ink),
                Left(Link("打开 LY-Link 官网", async () => await Launcher.LaunchUriAsync(new("https://link.lyiot.cn/flash"))))), Soft, 16));
            foreach (var (n, title, info) in new[] {
                ("01", "核对算法", "搜索芯片和系列，按板上实际型号复核容量。"),
                ("02", "编排分区", "添加 BOOT、APP 或数据文件，保留地址空洞。"),
                ("03", "导出生产工程", "设置双序列号、次数上限，另存后到「离线烧录」部署。") })
                editor.Children.Add(Cols((-1, Anchor(Badge(n, Muted, Bg), 0, 0, 12)), (1, V(3, T(title, 14, true), Wrap(info)))));
        }
        else
        {
            bool edit = current.Editable;
            editor.Children.Add(Box(V(6, Between(T(current.Name, 17, true), Badge(edit ? "可编辑" : "只读")),
                Mono($"{current.Algorithm}   ·   0x{current.Base:X8}   ·   {current.Capacity / 1024:N0} KiB"),
                Wrap(current.Mode, 13, edit ? Muted : Gold),
                Wrap(current.BoardCapacity.HasValue ? $"本次容量限制 {current.EffectiveCapacity:N0} B" : "请在生产参数中核对开发板实际容量。", 12), Wrap($"{Path.GetFileName(jobSource)}   ·   {jobStatus}", 12, Blue)), Soft, 12));
            editor.Children.Add(JobMap(current));
            editor.Children.Add(Between(T($"固件分区    {current.RegionCount} / 4", 14, true),
                H(5, Allow(Link("撤销", UndoJob), jobUndo.Count != 0),
                    Allow(Btn("添加固件", AddJobData, "\uE710"), edit && current.RegionCount < 4))));
            if (edit && current.RegionCount < 4) EnableJobDrop(editor, current);
            if (current.RegionCount == 0) editor.Children.Add(Wrap("支持 BIN、HEX、ELF、AXF 和匹配型号的 UF2。每个独立地址段占用一个分区。"));
            for (int i = 0; i < current.RegionCount; i++)
            {
                int index = i;
                var r = current.Regions[i];
                var row = V(3, Mono($"0x{r.Address:X8} — 0x{r.End - 1:X8}", 14, Blue),
                    Small($"{r.Data.Length:N0} B   ·   {Convert.ToHexString(r.Data.AsSpan(0, Math.Min(8, r.Data.Length)))}"));
                editor.Children.Add(Cols((-1, Anchor(Badge($"{i + 1:D2}", Muted, Bg), 0, 0, 10)), (1, row),
                    (-1, Link("详情", () => JobRegion(current, index))),
                    (-1, Allow(Link("替换", () => AddJobData(null, index)), edit)),
                    (-1, Allow(Btn("", () =>
                    {
                        UpdateJob(current with { Regions = current.Regions.Where((_, j) => j != index).ToArray() }, true);
                        Render();
                    }, "\uE74D", "flat", "移除分区 " + (index + 1)), edit))));
            }
            editor.Children.Add(Rule());
            editor.Children.Add(Between(T(current.RunLimit == 0 ? "执行次数不限" : $"最多执行 {current.RunLimit:N0} 次", 14, true),
                Allow(Link("修改生产参数", JobSettings), edit)));
            foreach (bool second in new[] { false, true })
            {
                var sn = second ? current.B : current.A;
                var title = second ? "SN B" : "SN A";
                editor.Children.Add(Cols((-1, Anchor(Badge(title, sn == null ? Muted : Blue, Bg), 0, 0, 10)),
                    (1, Middle(Wrap(current.SerialDescription(second)))),
                    (-1, Allow(Link("设置 " + title, () => JobSerial(second)), edit && current.RegionCount > 0))));
            }
            editor.Children.Add(Left(Link("预演序列号与生产策略", JobSerialLab)));
            editor.Children.Add(Between(Wrap("请按实际 Flash 容量核对分区与序列号。", 12, Gold),
                Allow(Btn("导出工程", ExportJob, "\uE74E", "blue"), current.CanDeploy)));
        }
        var left = Panel(editor);
        var right = Panel(JobLibrary());
        return narrow ? V(12, left, right) : Cols((1.4, left), (1, Anchor(right, 12)));
    }

    FrameworkElement JobLibrary()
    {
        var query = new TextBox { PlaceholderText = "型号、厂商或算法 ID", Text = jobQuery, MaxLength = 64 };
        var rows = V(10);
        void Show()
        {
            rows.Children.Clear();
            var all = LyLinkAlgorithmCatalog.Search(jobQuery, out bool family);
            int count = all.Length;
            if (jobOffset >= count) jobOffset = 0;
            rows.Children.Add(Between(T(family ? $"系列候选 · {count} 项" : $"找到 {count:N0} 项", 13, true, family ? Gold : Blue),
                H(4, Allow(Btn("", () => { jobOffset -= 4; Show(); }, "\uE76B", "flat", "上一页"), jobOffset >= 4),
                Small($"{jobOffset / 4 + 1} / {Math.Max(1, (count + 3) / 4)}"),
                Allow(Btn("", () => { jobOffset += 4; Show(); }, "\uE76C", "flat", "下一页"), jobOffset + 4 < count))));
            foreach (var r in all.Skip(jobOffset).Take(4))
            {
                var id = Mono(r.Id, 14, Blue); id.IsTextSelectionEnabled = true;
                rows.Children.Add(V(4, Rule(), Between(id, Badge(r.Vendor, Muted, Bg)),
                    T(r.Name, 13, true), Mono($"0x{r.Address:X8}    {r.Capacity:N0} B", 12, Muted),
                    Small($"{r.Series}    {r.Devices}")));
            }
            if (count == 0) rows.Children.Add(Wrap("未收录该型号。尝试输入更短的系列名。"));
        }
        query.TextChanged += (_, _) => { jobQuery = query.Text; jobOffset = 0; Show(); };
        Show();
        return V(10, Between(T("芯片算法库", 16, true), Badge($"{LyLinkAlgorithmCatalog.Count:N0} 项")), query,
            Wrap("目录仅供选型。相同算法可能对应不同厂商，容量为算法上限。STM32F103RC 实际为 256 KiB。", 12), rows);
    }
}
