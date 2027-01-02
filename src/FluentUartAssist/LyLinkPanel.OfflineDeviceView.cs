using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private static string OfflineFields(LyLinkMaintenanceSnapshot snapshot) =>
        string.Join("\n", snapshot.Fields.Select(p => $"{p.Key}    {(p.Value.Length == 0 ? "（空）" : p.Value)}"));

    private static string OfflineChanges(LyLinkMaintenanceSnapshot before, LyLinkMaintenanceSnapshot after)
    {
        var changes = before.Compare(after);
        return changes.Count == 0 ? "设备返回的字段未变化" : string.Join("\n", changes.Select(c =>
            $"{c.Key}    {c.Before ?? "未报告"}  →  {c.After ?? "未报告"}"));
    }

    private FrameworkElement OfflineDevicePage()
    {
        var current = offlineSnapshot;
        string? name = current == null ? null : LyLinkOfflineDevice.TaskName(current);
        bool ready = OfflineReady && current != null && offlineProgress?.Idle == true;
        string note = !online ? "请在顶部连接本地有线调试器。未连接时可检查工程包。" :
            Tracing || listening ? "请先停止变量追踪和 UART / RTT 数据监听。" :
            $"{ActiveSerial}   ·   {RouteName}   ·   固件 {session?.Version}";
        var header = Between(H(10, I("\uE950", 20, Blue), T("离线任务", 18, true)),
            Allow(Btn("查询任务与计数", RefreshOffline, "\uE72C", "blue"), OfflineReady));
        var device = V(9, header, Wrap(note, 13));
        if (offlineMessage.Length > 0)
            device.Children.Add(Box(Wrap(offlineMessage, 13, offlineWarning ? Gold : Green), Bg, 10));
        if (OfflineDeviceBusy)
        {
            var state = Wrap("正在核对设备…", 13, Blue);
            var bar = new ProgressBar { IsIndeterminate = true, Height = 6, Foreground = B(Blue) };
            refresh.Add(() =>
            {
                var p = current == null ? offlineProgress : null;
                state.Text = p?.Description ?? hint;
                bool measured = p?.Size > 0 && p.Done.HasValue && p.Done <= p.Size;
                bar.IsIndeterminate = !measured;
                if (measured) bar.Value = 100d * p!.Done!.Value / p.Size!.Value;
            });
            device.Children.Add(V(7, bar, state));
        }
        else if (current != null)
        {
            device.Children.Add(Rule());
            device.Children.Add(Between(T(name ?? "任务名未确认", 16, true), Badge($"快照  {current.CapturedAt:HH:mm:ss}")));
            if (offlineProgress is { } status)
                device.Children.Add(Wrap(status.Description + (status.Idle ? "  ·  空闲" : "  ·  忙或状态未知"), 13, Ink));
            var counters = LyLinkBatchSummary.From(current.Fields);
            device.Children.Add(Box(Cols((1, V(4, Small("累计"), T(counters.Total, 16, true))),
                (1, V(4, Small("成功"), T(counters.Passed, 16, true, Green))),
                (1, V(4, Small("失败"), T(counters.Failed, 16, true))),
                (1, V(4, Small("剩余"), T(counters.Left, 16, true, Blue)))), Bg, 10));
            device.Children.Add(new ScrollViewer { MaxHeight = 165, Content = FlashText(OfflineFields(current)) });
            if (offlinePrevious is { } before && before.Serial == current.Serial)
                device.Children.Add(Box(Wrap(OfflineChanges(before, current), 13, Ink), Bg, 9));
        }
        if (!OfflineDeviceBusy)
        {
            device.Children.Add(Wrap(current == null ? "查询仅回读调试器任务，不访问目标 MCU。请以调试器屏幕核对计数。" :
                "计数按调试器原字段显示，未报告的值未知。操作后请重新查询。", 12));
            var run = Allow(Btn("核对并执行", () => StartOfflineOperation(true), "\uE768", "red"), ready && name != null);
            device.Children.Add(Between(Wrap("仅执行调试器内的任务。核对会访问 SWD，确认执行后可能擦写目标并消耗次数。", 13, Gold), run));
        }

        var choose = Allow(Btn("选择工程包", SelectOfflinePackage, "\uE8E5"), OfflineIdle);
        var package = V(9, Between(T("部署原始工程包", 16, true), choose));
        if (offlinePackage is { } file)
        {
            package.Children.Add(Wrap($"{file.Name}  ·  {FlashSize(file.Size)}", 14, Ink));
            package.Children.Add(FlashText(file.Job.Summary));
            package.Children.Add(Small("原包 SHA-256"));
            package.Children.Add(FlashText(file.Digest, 12));
            if (!file.Job.CanDeploy || file.Job.AutoFlash)
                package.Children.Add(Wrap("该包启用了自动触发或含未支持的配置，只可预览。", 13, Red));
        }
        package.Children.Add(Between(Wrap("只接收可信来源的 .lylink。部署会覆盖调试器任务，完成后不会自动执行。", 13),
            Allow(Btn("核对并部署", () => StartOfflineOperation(false), "\uE898"),
                ready && offlinePackage?.Job is { CanDeploy: true, AutoFlash: false })));
        var log = V(8, Between(H(8, T("操作记录", 16, true), Badge($"{offlineRecords.Count}")),
            H(6, Allow(Link("打开存档", LoadOfflineBatch), OfflineIdle),
                Allow(Link("导出 CSV", CsvOfflineRecords), OfflineIdle && offlineRecords.Count > 0),
                Allow(Btn("导出 JSON", ExportOfflineRecords, "\uE74E", "link"), OfflineIdle && offlineRecords.Count > 0))));
        log.Children.Add(Wrap("本窗口保留最近 100 次提交和前后快照。关闭前可导出存档。", 12));
        if (offlineRecords.Count > 0)
        {
            var list = V(7);
            foreach (var item in offlineRecords)
            {
                var entry = V(4, T($"{item.Operation}   ·   {item.TaskName}", 14, true),
                    Small($"{item.At:MM-dd HH:mm:ss}   ·   {item.Serial}"), Wrap(item.Result, 13));
                list.Children.Add(Between(entry, Link("详情", () => ShowOfflineRecord(item))));
                list.Children.Add(Rule());
            }
            log.Children.Add(new ScrollViewer { Content = list, MaxHeight = 232 });
        }
        var body = V(11, Panel(device, 14), Panel(package, 14), Panel(log, 14));
        if (recordedBatch.Length != 0)
        {
            var records = V(6);
            foreach (var item in recordedBatch)
                records.Children.Add(Between(Wrap($"{item.At:yyyy-MM-dd HH:mm:ss}    {item.Serial}    {item.Operation}  ·  {item.TaskName}"), Link("详情", () => ShowOfflineRecord(item))));
            body.Children.Add(Panel(V(8, Between(T($"只读存档  ·  {recordedName}", 15, true), Link("关闭", () => { recordedBatch = []; Render(); })),
                Wrap("存档单独显示，不会改变设备状态或用于执行烧录。", 12),
                new ScrollViewer { Content = records, MaxHeight = 220 })));
        }
        return body;
    }

    private async void ShowOfflineRecord(OfflineRecord item)
    {
        var content = V(9, Wrap($"{item.At:yyyy-MM-dd HH:mm:ss}  ·  {item.Serial}", 13),
            Wrap($"{item.Operation}  ·  {item.TaskName}  ·  {item.Target ?? "调试器任务槽"}", 15, Ink),
            Wrap(item.Result, 14, Ink));
        if (item.PackageSha256 != null) content.Children.Add(FlashText("SHA-256\n" + item.PackageSha256));
        if (item.Progress != null) content.Children.Add(Wrap(item.Progress.Description, 13));
        content.Children.Add(T("提交前", 14, true));
        content.Children.Add(FlashText(OfflineFields(item.Before)));
        content.Children.Add(T("提交后", 14, true));
        if (item.After != null)
        {
            content.Children.Add(FlashText(OfflineFields(item.After)));
            content.Children.Add(Wrap(OfflineChanges(item.Before, item.After), 13, Ink));
        }
        else content.Children.Add(Wrap("未取得本次任务的回读快照。"));
        await Dialog("离线任务记录", Sized(new ScrollViewer { Content = content, MaxHeight = 420 }, 400));
    }

    private async Task<bool> ConfirmOffline(LyLinkOfflineDevice operation, LyLinkOfflineVolume? volume,
        LyLinkOfflinePackage? package, string name)
    {
        bool execute = volume == null;
        var device = operation.Snapshot;
        var content = V(9, Wrap($"{device.Product}   ·   {device.Serial}   ·   {device.Firmware}", 14, Ink),
            T("当前任务与计数", 14, true), FlashText(OfflineFields(device)), Rule());
        TextBox? typed = null;
        if (execute)
        {
            var targetInfo = operation.Target!;
            content.Children.Add(Wrap($"本地目标  {targetInfo.Model}   ·   CPUID 0x{targetInfo.CpuId:X8}", 14, Ink));
            content.Children.Add(Wrap("将提交一次缓存任务，可能擦除目标 Flash。失败可能消耗次数，掉电可能跳过序列号。请保持供电。", 13, Red));
            typed = new TextBox { Header = "输入调试器屏幕上的任务名，须与回读一致", MaxLength = 64 };
            content.Children.Add(typed);
        }
        else
        {
            content.Children.Add(T($"将覆盖任务槽  ·  {volume!.Drive}  ·  磁盘 {volume.Disk}", 15, true));
            content.Children.Add(FlashText(package!.Job.Summary));
            content.Children.Add(FlashText("原包 SHA-256\n" + package.Digest, 12));
            content.Children.Add(Wrap("工程包含在目标上执行的算法，只可使用可信来源。覆盖前请备份旧工程并记录计数。此次不会发送执行命令。", 13, Red));
        }
        var confirm = new CheckBox { Content = Wrap(execute ? "已核对屏幕任务、目标型号、剩余次数和备份" :
            "已核对可信来源、摘要、算法、目标型号和擦除方式", 13, Ink) };
        content.Children.Add(confirm);
        var dialog = new ContentDialog
        {
            Title = execute ? "确认执行缓存任务" : "确认覆盖调试器任务", XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme, DefaultButton = ContentDialogButton.Close,
            PrimaryButtonText = execute ? "执行一次" : "传输原包", IsPrimaryButtonEnabled = false, CloseButtonText = "取消",
            Content = Sized(new ScrollViewer { MaxHeight = 420, Content = content }, 440)
        };
        bool Ready() => confirm.IsChecked == true && (typed == null || typed.Text == name && operation.HasTaskName(typed.Text));
        confirm.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = Ready();
        confirm.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        if (typed != null) typed.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = Ready();
        modal = true;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary && Ready(); }
        finally { modal = false; }
    }
}
