using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private static readonly double[] PowerDurations = [.1, .25, .5, 1, 2, 5, 10, 20, 30, 60];
    private readonly Lazy<LyLinkSample[]> powerDemoData = new(LyLinkPowerAnalysis.Demo);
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

    private static string PowerDurationLabel(double duration) => duration < 1 ? $"{duration * 1000:0} ms" : $"{duration:0} 秒";

    private FrameworkElement PowerAnalyzerPage()
    {
        bool connected = online && Meter is { Present: true };
        bool demo = !connected && Points.Count == 0;
        bool fixedView = !connected || history.Paused;
        var data = demo ? powerDemoData.Value : Points;
        if (!ReferenceEquals(data, powerSource))
        {
            powerSource = data;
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
            chartBody.Children.Add(Wrap(online ? "探针未提供功耗读数，当前展示模拟波形。" :
                "离线示例含两处缺采。连接带功耗传感器的探针后切换到实测数据。", 13));
        else chartBody.Children.Add(Wrap("探针已断开。当前保留上次会话的样本，重新连接前请先导出。", 13));
        chartBody.Children.Add(controls);
        chartBody.Children.Add(chart);
        chartBody.Children.Add(navigator);

        var selectMarker = Segments(["定位 A", "定位 B"], powerPickB ? 1 : 0,
            i => { powerPickB = i == 1; Render(); });
        var markerActions = H(4, selectMarker, Allow(Link("清除", () => { ClearMeasurement(); Render(); }),
            powerA != null || powerB != null));
        chartBody.Children.Add(Between(Small("滚轮缩放，单击曲线放置游标"), markerActions));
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
            (1, Panel(markers, 14)))) : Cols((1, Anchor(plot, 0, 0, 12)),
                (-1, Sized(V(12, Panel(statistics, 14), Panel(markers, 14)), 254)));
        return connected ? V(12, body, Controls(false)) : body;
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
