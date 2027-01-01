using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    // Borrow the owner window's existing RX log. Never open, close or reconfigure its COM device.
    internal Func<(SerialSession? Session, TrafficLog Log)>? ScopeSerialSource { get; set; }
    private readonly DispatcherTimer scopeTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Stopwatch scopeClock = new();
    private readonly int[] scopeDepths = [128, 512, 2048, 8192, LyLinkScope.Capacity];
    private LyLinkScope? scope;
    private SerialSession? scopeSerial;
    private LyLinkMonitor? scopeMonitor;
    private LyLinkScopeSample[]? scopeFrozen;
    private LyLinkScopeEdge scopeEdge;
    private int scopeSource, scopeChannel, scopeRate, scopeWidth = 1, scopeOffset, scopeMask = 255;
    private long scopeInitialBytes;
    private uint scopeBaud;
    private bool scopeRtt, scopeFixed, scopeDemo;
    private double scopeLevel, scopeMin = -1, scopeMax = 1;
    private string scopeNote = "", scopeOrigin = "";
    private Action? scopeRepaint;
    private bool scopeRunning;
    private bool ScopeHasData => scopeRunning || scope?.Count > 0;
    private int ScopeRate => (scope == null ? scopeSource == 2 : scopeDemo) ? 1000 : scopeRate;
    private int ScopeDepth => scopeDepths[scopeWidth];
    private bool ScopeTapLocal => listening && LyLinkRoute.From(radio) is { CanSend: true, Mac: null };

    private void DisposeScope()
    {
        scopeTimer.Stop();
        scopeTimer.Tick -= TickScope;
        scopeClock.Stop();
        scopeRunning = false;
        scopeSerial = null;
        scopeMonitor = null;
        scopeRepaint = null;
    }

    private void StopScope(string note)
    {
        DisposeScope();
        scopeFrozen = null;
        scopeOffset = 0;
        scopeNote = note;
        if (!disposed && page == 12) Render();
    }

    private async void ClearScope()
    {
        if (scopeRunning || disposed || modal) return;
        if (scope?.Count > 0 && !await Dialog("清空示波器", Wrap("将清空本次波形和测量结果，串口原始日志保持不变。"), "清空")) return;
        scope = null;
        scopeFrozen = null;
        scopeOffset = 0;
        scopeOrigin = scopeNote = "";
        Render();
    }

    private async void StartScope()
    {
        if (scopeRunning || disposed || modal || page != 12) return;
        if (scope?.Count > 0 && !await Dialog("开始新采集", Wrap("当前示波器记录会被替换。如需留存，请先导出 CSV。"), "开始采集")) return;
        if (disposed || page != 12 || scopeRunning) return;
        long cursor = 0;
        if (scopeSource == 0)
        {
            if (ScopeSerialSource?.Invoke() is not { Session: { } current } source || current.Completion.IsCompleted)
            { Warn("先在本窗口的「串口终端」连接设备。示波器共用已连接的接收流，不会重复打开串口。"); return; }
            scopeSerial = current;
            cursor = source.Log.State.LastId;
            scopeOrigin = $"{current.Options.PortName}  ·  {current.Options.BaudRate} Bd";
        }
        else if (scopeSource == 1)
        {
            if (!ScopeTapLocal || monitor.Last is not { } first || first.Syncing || first.LineError)
            { Warn("请先在「UART / RTT」开启有线旁路监听，并核对接线和波特率。"); return; }
            scopeMonitor = monitor;
            scopeInitialBytes = monitor.InitialBytes;
            scopeRtt = first.Rtt;
            scopeBaud = first.BaudRate;
            scopeOrigin = $"{session?.Hid.Serial}  ·  " + (scopeRtt ? "RTT" : $"UART  {scopeBaud} Bd");
        }
        else scopeOrigin = "三通道示例  ·  1000 点/s";
        error = scopeNote = "";
        scopeDemo = scopeSource == 2;
        scope = new(new(scopeEdge, scopeChannel, scopeLevel, ScopeDepth), cursor);
        if (scopeSource != 2) scope.Discontinuity(); // The first bytes may be the tail of an old line.
        scopeOffset = 0;
        scopeMask = 255;
        scopeFrozen = null;
        scopeRunning = true;
        scopeClock.Restart();
        scopeTimer.Tick += TickScope;
        scopeTimer.Start();
        if (scopeSource == 2) FeedScopeDemo(scope, 512);
        if (scope.Complete) StopScope("单次触发已完成");
        else Render();
    }

    private static void FeedScopeDemo(LyLinkScope capture, int count)
    {
        var data = new StringBuilder();
        for (long i = capture.Total; i < capture.Total + count; i++)
        {
            double phase = i * Math.Tau / 160;
            data.AppendLine(FormattableString.Invariant(
                $"Sine={2 * Math.Sin(phase):F4},Gate={(i % 320 < 90 ? 1.4 : -.85):F2},Sense={.5 * Math.Cos(phase * 3) + .12 * Math.Sin(phase * 14):F4}"));
        }
        capture.Push(Encoding.ASCII.GetBytes(data.ToString()), (capture.Total + count) / 1000d);
    }

    private void AcceptScopeTap(LyLinkTapFrame frame)
    {
        if (!scopeRunning || scopeSource != 1 || scope == null || scope.Complete) return;
        if (!ScopeTapLocal || scopeMonitor != monitor || scopeRtt != frame.Rtt || scopeBaud != frame.BaudRate)
        { StopScope("旁路来源或波特率已变化，已保留原采集。"); return; }
        if (frame.Syncing || frame.LineError || monitor.InitialBytes != scopeInitialBytes)
        {
            scopeInitialBytes = monitor.InitialBytes;
            scope.Discontinuity(frame.Dropped);
            return;
        }
        if (frame.Dropped > 0) scope.Discontinuity(frame.Dropped);
        scope.Push(frame.Data, scopeClock.Elapsed.TotalSeconds);
    }

    private void TickScope(object? sender, object args)
    {
        if (!scopeRunning || disposed || scope == null) return;
        if (scopeSource == 0)
        {
            if (ScopeSerialSource?.Invoke() is not { Session: { } current } source || current != scopeSerial)
            { StopScope("串口已断开或更换，记录已保留。"); return; }
            scope.Drain(source.Log, scopeClock.Elapsed.TotalSeconds);
            if (current.Completion.IsCompleted) { StopScope("串口已停止，记录已保留。"); return; }
        }
        else if (scopeSource == 1)
        {
            if (!ScopeTapLocal || scopeMonitor != monitor) { StopScope("有线监听已结束，记录已保留。"); return; }
        }
        else FeedScopeDemo(scope, 80);
        if (scope.WaitingForChannel)
        { StopScope($"数据只有 {scope.Names.Count} 路。请重新选择触发通道。"); return; }
        if (scope.Complete) { StopScope($"单次触发完成  ·  触发点 #{scope.TriggerIndex}"); return; }
        if (!visible || page != 12) return;
        if (scope.Count > 0 && scopeRepaint == null) Render();
        else scopeRepaint?.Invoke();
    }

    private void FreezeScope()
    {
        if (scope == null || !scopeRunning || scope.Count == 0) return;
        scopeFrozen = scopeFrozen == null ? scope.Window(LyLinkScope.Capacity) : null;
        scopeOffset = 0;
        Render();
    }

    private async void ExportScope()
    {
        if (scope == null || scope.Count == 0 || modal || disposed || XamlRoot == null) return;
        var rows = scopeFrozen ?? scope.Window(LyLinkScope.Capacity);
        var names = scope.Names;
        var trigger = scope.TriggerIndex;
        int rate = ScopeRate;
        modal = true;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"Scope-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".csv" };
            picker.FileTypeChoices.Add("示波器采样", new[] { ".csv" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 .csv 文件。");
            string text = await Task.Run(() => LyLinkScope.Csv(names, rows, trigger, rate));
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(true));
            scopeNote = $"已导出 {rows.Length:N0} 点  ·  {System.IO.Path.GetFileName(path)}";
            Log("示波器", scopeNote);
        }
        catch (Exception ex) { if (!disposed) Warn("导出示波器记录失败 · " + ex.Message); }
        finally { modal = false; if (!disposed && page == 12) Render(); }
    }

    private async void ScopeSettings()
    {
        if (modal || disposed || XamlRoot == null) return;
        var edge = Select("触发方式", ["连续采集", "上升沿", "下降沿"], (int)scopeEdge, _ => { }, 144);
        var channel = Select("触发通道", Enumerable.Range(1, 8).Select(i => $"CH{i}").ToArray(), scopeChannel, _ => { }, 104);
        static TextBox Number(string title, double value) => new()
        { Header = title, Text = value.ToString("R", CultureInfo.InvariantCulture), MaxLength = 30, Width = 126 };
        var level = Number("阈值", scopeLevel);
        var min = Number("最小值", scopeMin);
        var max = Number("最大值", scopeMax);
        var rate = Number("采样率（点/s）", scopeSource == 2 ? 1000 : scopeRate);
        var manual = new CheckBox { Content = "固定量程", IsChecked = scopeFixed };
        edge.IsEnabled = !scopeRunning;
        rate.IsEnabled = scopeSource != 2 && !scopeRunning;
        var note = Wrap("", 13, Red);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "触发与坐标", RequestedTheme = ActualTheme, CloseButtonText = "取消",
            PrimaryButtonText = "应用", Content = Sized(new ScrollViewer { MaxHeight = 416, Content = V(10,
                T("下次采集", 14, true), H(10, edge, channel, level),
                Wrap("边沿触发只捕获一次，触发后的采样占窗口一半。采集中可调整纵轴。", 13),
                H(12, rate, Small("0 表示以采样点为横轴")),
                Wrap("采样率需与目标程序的固定输出频率一致，不能用波特率代替。", 13), Rule(),
                H(12, manual, min, max), note) }, 416)
        };
        double lo = scopeMin, hi = scopeMax, threshold = scopeLevel;
        int hz = scopeRate;
        static bool Valid(TextBox box, out double n) =>
            double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n) && Math.Abs(n) <= 1e100;
        void Check()
        {
            min.IsEnabled = max.IsEnabled = manual.IsChecked == true;
            channel.IsEnabled = level.IsEnabled = !scopeRunning && edge.SelectedIndex > 0;
            bool ok = !min.IsEnabled || Valid(min, out lo) && Valid(max, out hi) && lo < hi;
            ok &= !level.IsEnabled || Valid(level, out threshold);
            ok &= !rate.IsEnabled || int.TryParse(rate.Text, out hz) && hz is >= 0 and <= 10000000;
            note.Text = ok ? "" : "请用小数点输入数值，量程下限须小于上限。采样率可填 0 至 10000000 的整数。";
            dialog.IsPrimaryButtonEnabled = ok;
        }
        foreach (var input in new[] { min, max, level, rate }) input.TextChanged += (_, _) => Check();
        manual.Checked += (_, _) => Check();
        manual.Unchecked += (_, _) => Check();
        edge.SelectionChanged += (_, _) => Check();
        Check();
        modal = true;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || disposed || !dialog.IsPrimaryButtonEnabled) return;
            scopeFixed = manual.IsChecked == true;
            if (scopeFixed) { scopeMin = lo; scopeMax = hi; }
            if (edge.IsEnabled)
            {
                scopeEdge = (LyLinkScopeEdge)edge.SelectedIndex;
                scopeChannel = channel.SelectedIndex;
                if (edge.SelectedIndex > 0) scopeLevel = threshold;
                if (rate.IsEnabled) scopeRate = hz;
            }
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; if (!disposed && page == 12) Render(); }
    }
}
