using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Text;
using System.Text.Json;
using Windows.ApplicationModel.DataTransfer;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private readonly HashSet<string> knownIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> peerSeen = new();
    private string journalQuery = "";
    private int journalFilter;
    private readonly List<int> openedTools = [];
    private readonly HashSet<int> favoriteTools = [];
    private sealed record DisplayChoices(int[] Stars, int TapFormat, int TuneScale, int WatchSeconds, int TaskRate, int TraceWidth, bool Separate);

    DisplayChoices Choices() => new([.. favoriteTools.Order()], tapFormat, tuneScale, span, rtosRefresh, rtosWidth, independent);
    string? lastChoices;

    void ReadDisplayChoices()
    {
        try
        {
            var path = LocalFiles.PathFor("ly-display.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 8192) return;
            var prefs = JsonSerializer.Deserialize<DisplayChoices>(File.ReadAllBytes(path));
            if (prefs?.Stars == null) return;
            favoriteTools.UnionWith(prefs.Stars.Where(i => i is >= 0 and < 25).Take(6));
            tapFormat = Math.Clamp(prefs.TapFormat, 0, 2);
            tuneScale = Math.Clamp(prefs.TuneScale, 0, TuneScaleFactors.Length - 1);
            span = Spans.Contains(prefs.WatchSeconds) ? prefs.WatchSeconds : span;
            rtosRefresh = Math.Clamp(prefs.TaskRate, 0, rtosRefreshMs.Length - 1);
            rtosWidth = Math.Clamp(prefs.TraceWidth, 0, RtosWidths.Length - 1);
            independent = prefs.Separate;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        finally { lastChoices = JsonSerializer.Serialize(Choices()); }
    }

    void SaveDisplayChoices()
    {
        try
        {
            var choices = Choices();
            var serialized = JsonSerializer.Serialize(choices);
            if (serialized == lastChoices) return;
            LocalFiles.Save(LocalFiles.PathFor("ly-display.json"), choices);
            lastChoices = serialized;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log("提示", "显示偏好未保存。"); }
    }

    async void OpenMaintenance()
    {
        if (!MaintenanceIdle || beforeUpgrade != null &&
            !await Dialog("打开历史记录", Wrap("只替换本窗口的对照记录，不改变设备上的任何内容。"), "选择文件")) return;
        try
        {
            if (await LabFile(false, "") is not string path || !MaintenanceIdle) return;
            var review = LyLinkReview.Parse(new UTF8Encoding(false, true).GetString(
                FirmwareFile.ReadLimited(path, 512 * 1024)).TrimStart('\uFEFF'));
            beforeUpgrade = review.Before;
            afterUpgrade = review.After;
            baselineConnection = null;
            maintenanceNote = $"已打开 {review.Before.CapturedAt:yyyy-MM-dd HH:mm} 的记录，仅供对照。请连接相同序列号后重新读取。";
            Render();
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
    }

    FrameworkElement DeviceChecks()
    {
        FrameworkElement Item(string name, string state, bool? ok) =>
            V(3, Small(name), T(state, 13, true, ok == true ? Green : ok == false ? Gold : Muted));
        return Panel(Cols((1, Item("USB 连接", "已连接", true)),
            (1, Item("功耗读取", session!.HasMeter ? "可用" : "未提供", session.HasMeter)),
            (1, Item("调试接口", HardwareBusy ? "使用中" : dap == null ? "尚未检查" : "已识别", dap == null ? null : true)),
            (1, Item("串口", PortBusy ? "使用中" : session.Device.Port ?? "未找到", !PortBusy && session.Device.Port != null)),
            (1, Item("无线设备", radio == null ? "未报告" : StateName(radio.State), radio == null ? null : true))), 12);
    }

    FrameworkElement Journal()
    {
        var search = new TextBox { Text = journalQuery, PlaceholderText = "搜索事件内容", MaxLength = 80 };
        var list = V(7);
        var count = Small("");
        var lines = new List<string>();
        void Copy(string text)
        {
            try
            {
                var data = new DataPackage(); data.SetText(text); Clipboard.SetContent(data);
                count.Text = "已复制";
            }
            catch (Exception ex) { count.Text = "复制失败 · " + ex.Message; }
        }
        void Draw()
        {
            list.Children.Clear(); lines.Clear();
            int i = 0;
            while (i < events.Count)
            {
                var e = events[i++];
                int start = i;
                while (i < events.Count && events[i].Kind == e.Kind && events[i].Text == e.Text) i++;
                bool issue = e.Kind is "提示" or "保护" or "缺采" or "断开" || e.Text.Contains("异常") || e.Text.Contains("失败");
                if (journalFilter == 1 && !issue || journalFilter == 2 && e.Kind != "无线" ||
                    journalFilter == 3 && e.Kind is not ("断开" or "连接" or "设备") ||
                    !(e.Kind + " " + e.Text).Contains(journalQuery.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                string end = i > start ? $" ×{i - start + 1}  ·  首次 {events[i - 1].At:HH:mm:ss.fff}" : "";
                var row = $"{e.At:yyyy-MM-dd HH:mm:ss.fff}  {e.Kind}  {e.Text}{end}";
                lines.Add(row);
                var body = Wrap(e.Text + end, 13, Ink); body.IsTextSelectionEnabled = true;
                list.Children.Add(Rule());
                list.Children.Add(Cols((-1, Sized(Mono(e.At.ToString("HH:mm:ss.fff"), 12, Muted), 102)),
                    (-1, Sized(Left(Badge(e.Kind, issue ? Gold : Blue, Bg)), 86)), (1, body),
                    (-1, Btn("", () => Copy(row), "\uE8C8", "flat", "复制此行"))));
            }
            count.Text = $"显示 {lines.Count} 组  ·  共 {events.Count} 条";
            if (lines.Count == 0) list.Children.Add(Center(Wrap("还没有匹配的事件。可清空筛选条件，或连接 LY-Link 后再查看。")));
        }
        async void Export()
        {
            if (modal || XamlRoot == null || lines.Count == 0) return;
            string preview = LyLinkReview.ForSharing(string.Join("\r\n", lines), knownIds);
            if (!await Dialog("导出筛选结果", Sized(V(9, Wrap("已隐藏识别到的序列号和设备地址。名称、文件名等仍可能含有个人信息，请核对后保存。"),
                new ScrollViewer { MaxHeight = 240, Content = Wrap(preview, 12, Ink) }), 412), "另存为文本") || disposed) return;
            try
            {
                modal = true;
                var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                    { SuggestedFileName = $"LY-Link-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".txt" };
                picker.FileTypeChoices.Add("事件记录", [".txt"]);
                if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
                if (!path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择文本文件。");
                await using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
                await f.WriteAsync(Encoding.UTF8.GetBytes(preview));
            }
            catch (Exception e) { if (!disposed) Warn(e.Message); }
            finally { modal = false; }
        }
        var filter = Select("筛选事件", ["全部事件", "需要关注", "无线连接", "设备连接"], journalFilter, i => { journalFilter = i; Draw(); }, 124);
        search.TextChanged += (_, _) => { journalQuery = search.Text; Draw(); };
        Draw();
        return Panel(V(10, Between(H(9, T("设备事件", 16, true), count),
            H(6, Btn("导出", Export, "\uE74E"), Link("清空", () => { events.Clear(); Draw(); }))),
            Cols((-1, filter), (1, Anchor(search, 8))), list), 15);
    }
}
