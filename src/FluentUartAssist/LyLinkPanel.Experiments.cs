using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Globalization;
using System.Text.Json;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    LyLinkTargetInfo? manualTarget;
    string? manualSerial;
    int manualRevision;
    bool ManualReady => imageFile == null && mcu != null && mcu == manualTarget && manualSerial == ActiveSerial &&
        manualRevision == targetRevision && watches.All(w => w.Symbol.Section == "SRAM");
    int tuneScale;
    double tuneResponse;
    static readonly double[] TuneScaleFactors = [1, .1, .01, .001, 10, 100];

    async void AddKnownAddress()
    {
        if (Tracing || busy || disposed || modal) return;
        if (mcu is not { HasRamMap: true } chip || session is not { } c)
        {
            if (session == null) { Warn("请先在顶部连接 LY-Link，再识别开发板并核对内存范围。"); return; }
            if (await Dialog("识别开发板", Wrap("需要先确认开发板的内存范围。请先退出其他调试器，识别成功后再添加地址。"), "识别"))
                InspectDap(true);
            return;
        }
        bool reset = !ManualReady;
        if (!reset && watches.Count >= 8) { Warn("最多观察 8 个地址。"); return; }
        var name = new TextBox { Header = "变量名称", MaxLength = 40, Text = $"value{(reset ? 1 : watches.Count + 1)}" };
        var address = new TextBox { Header = "内存地址 · 十六进制", Text = $"0x{chip.RamStart:X8}", MaxLength = 10 };
        var types = new[] { 1, 2, 4, 8 }.SelectMany(n => LyLinkWatchVariable.Types(n).Select(t => (Width: n, Code: t))).ToArray();
        int index = Array.FindIndex(types, x => x.Code == ValueTypeCode.UInt32);
        var type = Select("数据类型", types.Select(x => $"{x.Code}  ·  {x.Width} B").ToArray(), index, i => index = i, 185);
        int revision = targetRevision;
        if (!await Dialog("按已知地址观察", Sized(V(10, T(chip.Model, 15, true),
            Mono($"0x{chip.RamStart:X8} — 0x{chip.RamStart + chip.RamSize - 1:X8}"), name, address, type,
            Wrap("只读开发板已报告的 SRAM。请对照编译结果核对地址和类型。" +
                (reset && watches.Count > 0 ? "本次会替换原列表。" : ""), 13, Gold)), 395), "添加地址")) return;
        if (samples > 0 && !await ReplaceSamples()) return;
        if (disposed || Tracing || busy || c != session || mcu != chip || revision != targetRevision) return;
        string input = address.Text.Trim();
        if (input.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) input = input[2..];
        var t = types[index];
        if (!uint.TryParse(input, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint addr) ||
            addr % Math.Min(4, t.Width) != 0 || !chip.ContainsRam(addr, t.Width) || string.IsNullOrWhiteSpace(name.Text) ||
            !reset && watches.Any(v => v.Symbol.Address == addr || v.Symbol.Name == name.Text.Trim()))
        { Warn("请核对地址范围和对齐方式。名称及地址不能重复。"); return; }
        if (reset) watches.Clear();
        ResetSeries();
        manualTarget = chip; manualSerial = ActiveSerial; manualRevision = revision;
        imageFile = null; imageName = "";
        watches.Add(new(new(name.Text.Trim(), addr, t.Width, false, "SRAM", t.Code), t.Code));
        Render();
    }

    async Task<string?> LabFile(bool save, string filename)
    {
        if (XamlRoot == null || disposed || modal) return null;
        modal = true;
        try
        {
            var id = XamlRoot.ContentIslandEnvironment.AppWindowId;
            if (save)
            {
                var pick = new FileSavePicker(id) { SuggestedFileName = filename, DefaultFileExtension = ".json" };
                pick.FileTypeChoices.Add("JSON 文件", [".json"]);
                if (await pick.PickSaveFileAsync() is not { Path: string path }) return null;
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(path))
                    throw new IOException("请选择新的 JSON 文件。");
                return path;
            }
            var open = new FileOpenPicker(id);
            open.FileTypeFilter.Add(".json");
            return (await open.PickSingleFileAsync())?.Path;
        }
        finally { modal = false; }
    }

    static async Task LabWrite<T>(string path, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("文件大于 8 MiB，请缩小记录范围。");
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        await output.WriteAsync(bytes);
    }

    async void WatchFile(bool save)
    {
        if (Tracing || imageFile is not { } file) return;
        try
        {
            if (await LabFile(save, "LY-Link-watches") is not string path || disposed || Tracing || imageFile != file) return;
            if (save) await LabWrite(path, new LyLinkWatchList(LyLinkWatchList.Identify(file), watches.ToArray()));
            else
            {
                if (new FileInfo(path).Length > 512 * 1024) throw new InvalidDataException("列表文件过大。");
                var config = JsonSerializer.Deserialize<LyLinkWatchList>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("列表无效。");
                var items = config.Resolve(file);
                if (samples > 0 && !await ReplaceSamples()) return;
                if (disposed || Tracing || imageFile != file) return;
                ResetSeries(); watches.Clear(); watches.AddRange(items);
            }
            traceNote = save ? "已保存观察列表。" : "列表与当前固件匹配，已恢复观察变量。";
            Render();
        }
        catch (Exception e) { if (!disposed) Warn("观察列表处理失败 · " + e.Message); }
    }

    FrameworkElement TuneChart()
    {
        var graph = new LyLinkWatchPlot { Height = 175 };
        var info = Wrap("", 12);
        var ratio = Select("显示倍率", ["× 1", "× 0.1", "× 0.01", "× 0.001", "× 10", "× 100"], tuneScale, i => { tuneScale = i; Render(); }, 109);
        var head = Between(H(6, T("参数趋势", 15, true), Badge(tuneName)), H(5, ratio, Link("实验对比", () => Experiments(true))));
        long seen = -1;
        refresh.Add(() =>
        {
            if (seen == tune.Count) return;
            seen = tune.Count;
            var s = tune.Trend(tuneName, TuneScaleFactors[tuneScale]);
            graph.Update(s, 10, false, dark, null, 0, LyLinkWatchFormat.Numeric);
            var writes = tune.Commands.Where(x => x.Name == tuneName).ToArray();
            info.Text = "最近 10 秒 · 倍率仅用于显示，写入使用原始整数。" +
                (writes.Length == 0 ? "" : $"  已发送 {writes.Length} 次 · 最近目标 {writes[^1].Target} · 当前读数 {tune.Get(tuneName)?.Value}");
        });
        return Panel(V(7, head, graph, info), 13);
    }

    LyLinkExperiment? watchReference, tuneReference;
    async void Experiments(bool parameter)
    {
        if (disposed || modal) return;
        var current = parameter ? tune.Trend(tuneName, TuneScaleFactors[tuneScale]).Where(p => p.Channel == 0).ToArray()
            : series.Window(span, traceStart).Where(s => double.IsFinite(s.Value)).ToArray();
        var saved = parameter ? tuneReference : watchReference;
        var choices = current.Select(s => (s.Channel, s.Name, s.Address, s.Type)).Distinct().ToArray();
        int choice = Math.Max(0, Array.FindIndex(choices, x => saved?.Samples[0].Name == x.Name &&
            saved.Samples[0].Type == x.Type && saved.Samples[0].Address == x.Address));
        var labels = choices.Select(x => parameter ? $"{x.Name}  ·  {x.Type}" : $"{x.Name}  ·  0x{x.Address:X8}").ToArray();
        var picker = Select("实验变量", labels, choices.Length > 0 ? choice : -1, i => choice = i, 300);
        int option = 0;
        var action = Select("操作", ["将当前曲线设为 A", "当前曲线与 A 对比", "保存当前曲线到文件", "从文件打开 A", "查看 A"], 0, i => option = i, 240);
        var edge = new CheckBox { Content = "按第一次上升沿对齐", IsChecked = false };
        try
        {
            if (!await Dialog("实验记录", Sized(V(9, Small(saved == null ? "尚未设置 A" : "A · " + saved.Title),
                action, picker, edge, Wrap("取打开本窗口时的单路曲线。只比较名称、地址、类型和显示倍率一致的变量，不会下发参数。", 13)), 388), "继续") || disposed) return;
            var samples = current.Where(s => (s.Channel, s.Name, s.Address, s.Type) == choices[choice]).ToArray();
            if (option <= 2 && samples.Length == 0) throw new InvalidDataException("请先接收变量数据。");
            if (samples.Length > 32768) throw new InvalidDataException("请缩短时间窗口至 32,768 点以内。");
            string selectedName = samples.Length == 0 ? "" : labels[choice];
            if (selectedName.Length > 76) selectedName = selectedName[..75] + "…";
            var now = new LyLinkExperiment($"{selectedName} · {DateTime.Now:HH:mm:ss}", samples);
            if (option == 2)
            {
                if (await LabFile(true, "LY-Link-experiment") is string path) await LabWrite(path, now);
                return;
            }
            if (option is 0 or 3)
            {
                if (option == 3)
                {
                    if (await LabFile(false, "experiment") is not string path) return;
                    now = await Task.Run(() => LyLinkExperiment.Open(path));
                }
                if (parameter) tuneReference = now; else watchReference = now;
                saved = now;
            }
            if (saved == null) throw new InvalidDataException("请先设置实验 A。");
            bool compare = option == 1;
            var points = LyLinkExperiment.Compare(saved.Samples, compare ? samples : saved.Samples, compare && edge.IsChecked == true);
            if (!compare) points = points.Where(p => p.Channel == 0).ToArray();
            var chart = new LyLinkWatchPlot { Height = 220 };
            var detail = Wrap(compare ? $"B · {now.Title}    /    末值差 B − A  {samples[^1].Value - saved.Samples[^1].Value:G6}" : "已保留为实验 A，下一次可与新曲线对比。", 13, LyLinkWatchPlot.ColorHex(1, dark));
            chart.Loaded += (_, _) => chart.Update(points, Math.Max(1, (int)Math.Ceiling(points[^1].Seconds)), false, dark, 0, 0, LyLinkWatchFormat.Numeric);
            await Dialog(compare ? "实验对比" : "实验 A", Sized(V(8, T("A · " + saved.Title, 13, true, LyLinkWatchPlot.ColorHex(0, dark)), detail, chart,
                Small(compare && edge.IsChecked == true ? "以各自首次上升沿为零点" : "以各自首个采样点为零点")), 428));
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
    }
}
