using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private static readonly double[] PowerDurations = [.1, .25, .5, 1, 2, 5, 10, 20, 30, 60, 120, 300];
    private readonly Lazy<LyLinkSample[]> powerDemoData = new(() => LyLinkPowerAnalysis.Demo(300));
    private bool powerLog;
    private double powerCapacity = 1000;
    private readonly List<double> powerMarks = [];
    private IReadOnlyList<LyLinkSample>? powerSource;
    private int powerScale = 6;
    private double powerOffset;
    private LyLinkSample? powerA, powerB;
    private bool powerPickB, powerSelection;

    private void ClearMeasurement()
    {
        powerA = powerB = null;
        powerPickB = powerSelection = false;
    }

    private static string PowerDurationLabel(double duration) => duration >= 120 ? $"{duration / 60:0} 分钟" : duration < 1 ? $"{duration * 1000:0} ms" : $"{duration:0} 秒";

    private FrameworkElement PowerAnalyzerPage()
    {
        bool connected = online && Meter is { Present: true };
        bool demo = !connected && Points.Count == 0;
        bool fixedView = !connected || history.Paused;
        var data = demo ? powerDemoData.Value : Points;
        if (!ReferenceEquals(data, powerSource))
        {
            powerSource = data;
            powerMarks.Clear();
            powerOffset = 0;
            ClearMeasurement();
        }
        double duration = PowerDurations[powerScale];
        double End() => LyLinkPowerAnalysis.End(data, duration, powerOffset);
        string unit = channel switch { 1 => "V", 2 => "mW", _ => "mA" };
        string ReadingText(double n) => Format(n, unit);
        double ValueAt(LyLinkSample s) => LyLinkPowerAnalysis.Value(s, channel);
        void Pin()
        {
            if (!fixedView && data.Count > 0)
            {
                history.Pause(true);
                powerSource = Points;
            }
        }
        void Zoom(int index, double cursor)
        {
            if (index < 0 || index >= PowerDurations.Length || index == powerScale) return;
            if (cursor > 0) Pin();
            if (data.Count > 0)
            {
                double newEnd = End() + cursor * (PowerDurations[index] - duration);
                powerOffset = data[^1].Seconds - LyLinkPowerAnalysis.End(data, PowerDurations[index], data[^1].Seconds - newEnd);
            }
            powerScale = index;
            Render();
        }

        string source = demo ? "模拟数据" : !connected ? "离线记录" : history.Paused ? "已暂停" : last!.Source;
        var title = H(10, T("功耗分析仪", 17, true), Badge(source, fixedView ? Gold : Green,
            fixedView ? dark ? "473A20" : "FFF4DB" : dark ? "193D35" : "E5F6EE", true));
        var durationList = Select("时间窗口", PowerDurations.Select(PowerDurationLabel).ToArray(), powerScale,
            i => Zoom(i, fixedView ? .5 : 0), 103);
        var actions = H(4,
            Allow(Btn("", () => Zoom(powerScale + 1, .5), "\uE71F", "flat", "缩小时间轴"), powerScale < PowerDurations.Length - 1),
            durationList, Allow(Btn("", () => Zoom(powerScale - 1, .5), "\uE8A3", "flat", "放大时间轴"), powerScale > 0));
        if (connected)
            actions.Children.Add(Btn(history.Paused ? "继续" : "暂停", () =>
            {
                if (data.Count == 0) return;
                history.Pause(!history.Paused);
                Render();
            }, history.Paused ? "\uE768" : "\uE769", "link"));
        var channels = Segments(["电流", "电压", "功率"], channel, i => { channel = i; Render(); });
        var extent = Small("");
        var chart = new LyLinkPlot { MinHeight = tall ? 255 : 205 };
        chart.Logarithmic = powerLog && channel == 0;
        chart.Marks = powerMarks;
        chart.Range = (start, finish) =>
        {
            var range = LyLinkPowerAnalysis.Slice(data, start, finish);
            if (range.Length < 2) return;
            Pin();
            powerA = range[0];
            powerB = range[^1];
            powerPickB = false;
            powerSelection = true;
            Render();
        };
        chart.Zoom = (step, pos) => Zoom(powerScale - step, pos);
        chart.Mark = (time, tolerance) =>
        {
            int index = LyLinkPowerAnalysis.Nearest(data, time, tolerance);
            if (index < 0 || data[index].Seconds < End() - duration || data[index].Seconds > End()) return;
            Pin();
            if (powerPickB) powerB = data[index]; else powerA = data[index];
            powerPickB = !powerPickB;
            powerSelection = powerA != null && powerB != null;
            Render();
        };
        var controls = Between(Left(channels), extent);
        var navigator = V(2);
        var chartBody = V(8, Between(title, actions));
        if (connected)
            chartBody.Children.Add(Cols((1, Reading("实时电流", 0)), (1, Reading("实时电压", 1)), (1, Reading("实时功率", 2))));
        else if (demo)
            chartBody.Children.Add(Wrap(online ? "LY-Link 未提供功耗读数，当前展示模拟波形。" :
                "离线示例含两处缺采。连接带功耗传感器的 LY-Link 后切换到实测数据。", 13));
        else chartBody.Children.Add(Wrap("LY-Link 已断开。当前保留上次会话的样本，重新连接前请先导出。", 13));
        chartBody.Children.Add(controls);
        var axis = Allow(Btn(powerLog && channel == 0 ? "对数电流" : "线性刻度", () =>
        {
            powerLog = !powerLog;
            Render();
        }, "", "flat", "切换电流刻度，保留零点和反向电流"), channel == 0);
        var mark = Btn("添加标记", () =>
        {
            if (data.Count == 0) return;
            var point = powerA ?? data[^1];
            Pin();
            if (!powerMarks.Contains(point.Seconds)) powerMarks.Add(point.Seconds);
            Render();
        }, "", "flat", "记录游标 A 的时间，尚未设置游标时标记最新读数");
        mark.IsEnabled = powerMarks.Count < 12;
        var tools = H(5, axis, mark,
            Allow(Link("清除标记", () => { powerMarks.Clear(); Render(); }), powerMarks.Count != 0));
        chartBody.Children.Add(Between(tools, Link("保存图片", () => SavePowerPlot(chart, demo))));
        chartBody.Children.Add(chart);
        if (powerMarks.Count > 0) chartBody.Children.Add(Wrap(string.Join("    ",
            powerMarks.Select((time, i) => $"M{i + 1}  {time:0.######} s")), 12));
        if (chart.Logarithmic) chartBody.Children.Add(Wrap("对称对数刻度保留零点与负值。读数和统计仍使用原始电流。", 12));
        chartBody.Children.Add(navigator);

        var selectMarker = Segments(["定位 A", "定位 B"], powerPickB ? 1 : 0,
            i => { powerPickB = i == 1; Render(); });
        var markerActions = H(4, selectMarker, Allow(Link("清除", () => { ClearMeasurement(); Render(); }),
            powerA != null || powerB != null));
        chartBody.Children.Add(Between(Small("拖动框选，单击放游标，滚轮缩放"), markerActions));
        string MarkerText(LyLinkSample? sample) => sample is { } point
            ? $"{point.Seconds:0.######} s   {ReadingText(ValueAt(point))}" : "未设置";
        bool pair = powerA.HasValue && powerB.HasValue;
        var markers = V(6, Between(Badge("A", Green, Bg), Mono(MarkerText(powerA), 14, Ink)),
            Between(Badge("B", Gold, Bg), Mono(MarkerText(powerB), 14, Ink)));
        if (powerA is { } a && powerB is { } b)
        {
            double dt = Math.Abs(b.Seconds - a.Seconds);
            markers.Children.Add(Rule());
            markers.Children.Add(Between(Small("时间差"), Mono($"{dt:0.######} s", 14, Ink)));
            markers.Children.Add(Between(Small("读数差 B − A"), Mono(ReadingText(ValueAt(b) - ValueAt(a)), 14, Ink)));
            markers.Children.Add(Left(Link("查看两游标之间", () =>
            {
                int index = Array.FindIndex(PowerDurations, length => length >= dt);
                powerScale = index < 0 ? PowerDurations.Length - 1 : index;
                double width = PowerDurations[powerScale];
                double wanted = (a.Seconds + b.Seconds + width) / 2;
                powerOffset = data[^1].Seconds - LyLinkPowerAnalysis.End(data, width, data[^1].Seconds - wanted);
                powerSelection = true;
                Render();
            })));
        }
        else markers.Children.Add(Wrap("游标吸附到实际样本。设置 A、B 后，可测量两点之间的能量和电量。", 13));

        var rangeChoice = Segments(["窗口", "A–B"], powerSelection ? 1 : 0, i =>
        {
            if (i == 1 && !pair) return;
            powerSelection = i == 1;
            Render();
        });
        var heading = Between(T("测量统计", 16, true), pair ? rangeChoice : Small("窗口"));
        var statistics = V(8, heading);
        TextBlock Stat(string label)
        {
            var value = Mono("—", 14, Ink);
            value.IsTextSelectionEnabled = true;
            statistics.Children.Add(Between(Small(label), value));
            return value;
        }
        var minimum = Stat("最小值");
        var maximum = Stat("最大值");
        var average = Stat("时间均值");
        var integral = Stat("能量");
        var charge = Stat("净电量");
        var coverage = Stat("有效时长");
        var summary = Small("");
        var samplesToSave = Array.Empty<LyLinkSample>();
        LyLinkPowerStats? stats = null;
        var save = Btn("导出 CSV", () => ExportPower(samplesToSave, null, demo), "\uE74E");
        var report = Btn("导出统计", () => ExportPower(samplesToSave, stats, demo), "", "link");
        statistics.Children.Add(summary);
        statistics.Children.Add(H(5, save, report));

        var battery = T("—", 16, true, Blue);
        var estimate = V(6, Between(T("估算续航", 15, true), Link($"{powerCapacity:G6} mAh", EditPowerBattery)),
            battery, Wrap("按所选区间的平均净电流估算，假设负载不变。不含缺采、转换损耗或电池衰减。", 12));
        void UpdateView()
        {
            double end = End();
            var view = LyLinkPowerAnalysis.Slice(data, end - duration, end);
            chart.Update(view, channel, duration, false, dark, end, powerA, powerB);
            extent.Text = $"{view.Length:N0} 点  ·  {end - duration:0.###} – {end:0.###} s";
            samplesToSave = powerSelection && powerA is { } left && powerB is { } right
                ? LyLinkPowerAnalysis.Slice(data, left.Seconds, right.Seconds) : view;
            stats = LyLinkPowerAnalysis.Measure(samplesToSave, channel);
            save.IsEnabled = report.IsEnabled = stats != null;
            var hours = stats == null ? null : LyLinkPowerAnalysis.Hours(stats, powerCapacity);
            battery.Text = hours == null ? "需有正向净电流" :
                hours >= 48 ? $"约 {hours / 24:G4} 天" : $"约 {hours:G4} 小时";
            minimum.Text = stats != null ? ReadingText(stats.Minimum) : "—";
            maximum.Text = stats != null ? ReadingText(stats.Maximum) : "—";
            average.Text = stats?.Mean is { } mean ? ReadingText(mean) : "—";
            integral.Text = stats is { CoveredSeconds: > 0 } ? $"{stats.EnergyMillijoules:0.######} mJ" : "—";
            charge.Text = stats is { CoveredSeconds: > 0 } ? $"{stats.ChargeMillicoulombs:0.######} mC" : "—";
            coverage.Text = stats != null ? $"{stats.CoveredSeconds:0.######} s" : "—";
            summary.Text = stats == null ? "此范围暂无采样" :
                $"{stats.Count:N0} 点  ·  {stats.Gaps} 处缺口" + (demo || lost == 0 ? "" : $"  ·  累计缺采 {lost:N0} 点");
            summary.Foreground = B(stats?.Gaps > 0 ? Gold : Muted);
        }
        if (fixedView && data.Count > 0)
        {
            double available = data[^1].Seconds - data[0].Seconds - duration;
            if (available > .0001)
            {
                var move = new Slider
                {
                    Maximum = available, Value = Math.Clamp(available - powerOffset, 0, available),
                    StepFrequency = .0001, IsThumbToolTipEnabled = false
                };
                AutomationProperties.SetName(move, "平移功耗窗口");
                move.ValueChanged += (_, e) =>
                {
                    if (!move.IsLoaded || disposed) return;
                    powerOffset = available - e.NewValue;
                    UpdateView();
                };
                navigator.Children.Add(Cols((-1, Anchor(Small("平移"), 0, 0, 10)), (1, move),
                    (-1, Link("末尾", () => { powerOffset = 0; Render(); }))));
            }
        }
        bool first = true;
        refresh.Add(() =>
        {
            if (first || !fixedView) UpdateView();
            first = false;
        });
        var plot = Panel(chartBody, 14);
        var body = tight ? (FrameworkElement)V(11, plot, Cols((1, Anchor(Panel(statistics, 14), 0, 0, 10)),
            (1, V(10, Panel(markers, 14), Panel(estimate, 14))))) : Cols((1, Anchor(plot, 0, 0, 12)),
                (-1, Sized(V(12, Panel(statistics, 14), Panel(markers, 14), Panel(estimate, 14)), 254)));
        return connected ? V(12, body, Controls(false)) : body;
    }

    private async void EditPowerBattery()
    {
        if (modal || disposed) return;
        var capacity = new TextBox { Header = "可用容量（mAh）", MaxLength = 10, Text = powerCapacity.ToString() };
        if (!await Dialog("估算电池续航", Sized(V(10, capacity,
            Wrap("仅影响此处的估算，不改变 LY-Link 的供电设置。", 13)), 320), "应用") || disposed) return;
        if (!double.TryParse(capacity.Text, out double value) || value is not (>= .01 and <= 1000000))
        { Warn("请输入 0.01 至 1000000 mAh。"); return; }
        powerCapacity = value;
        Render();
    }

    private async void SavePowerPlot(LyLinkPlot plot, bool demo)
    {
        if (disposed || modal || XamlRoot == null) return;
        modal = true;
        try
        {
            byte[] snapshot = plot.Png();
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"LY-Link-{(demo ? "SIM" : "Power")}-{DateTime.Now:yyyyMMdd-HHmmss}",
                DefaultFileExtension = ".png"
            };
            picker.FileTypeChoices.Add("波形图片", new[] { ".png" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 .png 文件。");
            await File.WriteAllBytesAsync(path, snapshot);
            Log("导出", "已保存功耗波形 · " + Path.GetFileName(path));
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
    }

    private async void ExportPower(LyLinkSample[] snapshot, LyLinkPowerStats? stats, bool demo)
    {
        if (snapshot.Length == 0 || disposed || modal || XamlRoot == null) return;
        int signal = channel;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"LY-Link-{(demo ? "SIM" : "Power")}-{(stats == null ? "Samples" : "Stats")}-{DateTime.Now:yyyyMMdd-HHmmss}",
                DefaultFileExtension = ".csv"
            };
            picker.FileTypeChoices.Add("CSV 表格", new[] { ".csv" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 .csv 文件。");
            string csv = await Task.Run(() => stats?.Csv(signal) ?? LyLinkHistory.Export(snapshot));
            await File.WriteAllTextAsync(path, csv, new UTF8Encoding(true));
            Log("导出", $"功耗分析 · {snapshot.Length:N0} 点 · {Path.GetFileName(path)}");
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
    }
}
