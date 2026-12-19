using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly List<(CheckBox Use, ComboBox When)> _samplePins = [];
    private CancellationTokenSource? _sampleStop;
    private LogicSession? _liveSession;
    private Task _samplingDrain = Task.CompletedTask;
    private SamplingView? _preview;
    private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private static readonly int[] Depths = [16384, 65536, 262144, 1048576, 4194304, 8388608, 16777216];

    private void PrepareSampling()
    {
        if (_samplePins.Count > 0) return;
        SampleRateBox.ItemsSource = LogicSampling.Rates.Select(r => r < 1_000_000 ? $"{r / 1000} kHz" : $"{r / 1_000_000} MHz").ToArray();
        SampleRateBox.SelectedIndex = 4;
        SampleDepth.ItemsSource = Depths.Select(d => d < 1048576 ? $"{d / 1024} KiSa" : $"{d / 1048576} MiSa").ToArray();
        SampleDepth.SelectedIndex = 3;
        SampleFolder.Text = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_settingsPath)!, "Captures");
        ToolTipService.SetToolTip(SampleFolder, SampleFolder.Text);
        for (int i = 0; i < 16; i++)
        {
            if (i % 2 == 0) SamplePins.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = new Grid { ColumnSpacing = 2 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var use = new CheckBox { MinWidth = 46, Padding = new Thickness(0), Content = $"D{i}", FontSize = 12, IsChecked = i < 8 };
            var when = new ComboBox
            {
                ItemsSource = new[] { "不限", "上升", "下降", "高", "低" },
                SelectedIndex = 0,
                FontSize = 12,
                Padding = new Thickness(4, 4, 2, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 0
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(when, $"D{i} 触发条件");
            ToolTipService.SetToolTip(when, $"D{i} · 不限 / 上升沿 / 下降沿 / 高电平 / 低电平");
            Grid.SetColumn(when, 1);
            row.Children.Add(use); row.Children.Add(when);
            Grid.SetRow(row, i / 2); Grid.SetColumn(row, i % 2);
            SamplePins.Children.Add(row);
            use.Click += (_, _) => UpdateSampleMode();
            _samplePins.Add((use, when));
        }
        _liveTimer.Tick += (_, _) => ShowLiveFrame();
        SampleRateBox.SelectionChanged += SampleModeChanged;
        SampleDepth.SelectionChanged += SampleModeChanged;
        UpdateSampleMode();
        ScanLogicUsb(this, new());
    }

    private async void ScanLogicUsb(object sender, RoutedEventArgs args)
    {
        if (_sampleStop != null) return;
        try
        {
            string? old = (SampleDevice.SelectedItem as DsLogic)?.Path;
            var found = await Task.Run(DsLogicUsb.Scan);
            if (_closed || _sampleStop != null) return;
            SampleDevice.ItemsSource = found;
            if (found.Length > 0) SampleDevice.SelectedIndex = Math.Max(0, Array.FindIndex(found, d => d.Path == old));
            SampleMessage(found.Length > 0 ? $"已发现 {found.Length} 台设备 · 请先释放 DSView 占用" : "未发现梦源设备，请连接 USB 并刷新。");
        }
        catch (Exception ex) { SampleMessage(ex.Message); }
    }

    private void SelectSamplePins(object sender, RoutedEventArgs args)
    {
        foreach (var item in _samplePins) item.Use.IsChecked = (string)((Button)sender).Tag == "all";
        UpdateSampleMode();
    }

    private void SampleMessage(string text)
    {
        SampleState.Text = text;
        ToolTipService.SetToolTip(SampleState, text);
    }
    private void SampleModeChanged(object sender, SelectionChangedEventArgs args) => UpdateSampleMode();

    private void UpdateSampleMode()
    {
        if (_samplePins.Count == 0 || SampleRateBox.SelectedIndex < 0 || SampleDepth.SelectedIndex < 0) return;
        bool raw = SampleMode.SelectedIndex == 2;
        SampleRepeats.Visibility = ShowFlash(SampleMode.SelectedIndex == 1);
        SampleTriggerPanel.Visibility = ShowFlash(!raw);
        foreach (var item in _samplePins) item.When.IsEnabled = !raw && item.Use.IsChecked == true;
        int count = _samplePins.Count(p => p.Use.IsChecked == true);
        long rate = LogicSampling.Rates[SampleRateBox.SelectedIndex];
        double ms = 1000.0 * Depths[SampleDepth.SelectedIndex] / rate;
        SampleHint.Text = $"{count} 通道 · {ms:0.###} ms/段 · {rate * count / 8e6:0.###} MB/s\n" +
            (raw ? "连续保存原始数据，忽略触发，按停止结束。" : "主机触发 · 每段保存到本机 DSL 文件。");
    }

    private async void PickSampleFolder(object sender, RoutedEventArgs args)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null && !_closed && _sampleStop == null)
        {
            SampleFolder.Text = folder.Path;
            ToolTipService.SetToolTip(SampleFolder, folder.Path);
        }
    }

    private async void BrowseSamples(object sender, RoutedEventArgs args)
    {
        try
        {
            Directory.CreateDirectory(SampleFolder.Text);
            await Windows.System.Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(SampleFolder.Text));
        }
        catch (Exception ex) { SampleMessage(ex.Message); }
    }

    private void StopAcquisition(object sender, RoutedEventArgs args)
    {
        SampleStop.IsEnabled = SampleNow.IsEnabled = false;
        SampleMessage("正在停止并保存已接收的数据…");
        _sampleStop?.Cancel();
    }

    private void StartAcquisition(object sender, RoutedEventArgs args)
    {
        bool now = ReferenceEquals(sender, SampleNow);
        if (_sampleStop != null)
        {
            if (now) _liveSession?.TriggerNow();
            return;
        }
        if (AnalysisBusy || _closed || _exiting) return;
        try
        {
            if (SampleDevice.SelectedItem is not DsLogic { Image: not null } probe)
                throw new InvalidOperationException("请选择受支持的 DSLogic Plus、Basic 或 U2Basic。");
            int repeat = SampleMode.SelectedIndex switch { 2 => 0, 1 => checked((int)SampleRepeats.Value), _ => 1 };
            var pins = _samplePins.Select((p, i) => p.Use.IsChecked == true ?
                new LogicPin(i, now || repeat == 0 ? LogicCondition.Ignore : (LogicCondition)p.When.SelectedIndex) : null)
                .OfType<LogicPin>().ToArray();
            var settings = new LogicSampling(LogicSampling.Rates[SampleRateBox.SelectedIndex], Depths[SampleDepth.SelectedIndex],
                pins, checked((int)SamplePosition.Value), repeat, SampleCombine.SelectedIndex == 1, SampleVth.Value);
            settings.Validate();
            if (repeat == 0 && settings.Depth < 1048576) throw new ArgumentException("连续记录请将每段深度设为 1 MiSa 或更大。");
            _samplingDrain = RunAcquisition(probe, settings);
        }
        catch (Exception ex) { SampleMessage(ex.Message); }
    }

    private async Task RunAcquisition(DsLogic probe, LogicSampling settings)
    {
        using var stop = _sampleStop = new();
        var session = _liveSession = new LogicSession(settings, SampleFolder.Text);
        var previous = _logic?.Plan;
        SampleScroll.IsEnabled = false;
        SampleInputs.Opacity = .65;
        SampleStart.IsEnabled = LogicProject.IsEnabled = LogicLink.IsEnabled = LogicOpen.IsEnabled = false;
        SampleNow.IsEnabled = settings.Triggered;
        SampleStop.IsEnabled = true;
        LogicMeasure.IsEnabled = LogicDecode.IsEnabled = false;
        LogicBody.Visibility = LogicEmpty.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = Visibility.Visible;
        LiveHeading.Text = "正在连接 " + probe.Model;
        LiveCanvas.Children.Clear();
        LiveStats.Text = "";
        SampleMessage("准备采集…");
        _preview = null;
        _liveTimer.Start();
        string status = "";
        try
        {
            await Task.Run(() => session.RunAsync((sampler, send, tick, token) => DsLogicUsb.Run(probe, settings, sampler, send, tick, token),
                state => Interlocked.Exchange(ref _preview, state), stop.Token));
            status = (stop.IsCancellationRequested ? "已停止" : "采集完成") + $" · 已保存 {session.Saved} 段 · 未检测到溢出";
            if (session.LastFile is string path && !_exiting && !_closed)
            {
                _liveTimer.Stop();
                LiveHeading.Text = "载入最后一段…";
                var (cap, report) = await Task.Run(() =>
                {
                    var data = LogicCapture.Open(path);
                    var plan = previous != null && previous.Buses.SelectMany(b => b.Pins).All(id => data.Channels.Any(c => c.Id == id)) ?
                        previous : new LogicPlan([new(LogicKind.Uart, data.Channels.MaxBy(c => c.Edges.Length)!.Id)]);
                    LogicFrame[] frames;
                    try { frames = ReferenceEquals(previous, plan) ? LogicDecoder.Decode(data, plan, default) : []; }
                    catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { frames = []; }
                    return (data, new LogicReport(data, plan, frames));
                });
                if (!_exiting && !_closed)
                {
                    SetTimeline(null);
                    InstallCapture(path, cap, report);
                    foreach (var pin in settings.Pins) _visiblePins.Add(pin.Id);
                    if (report.Frames.Length == 0) LogicNoRows.Text = "已载入波形，可在「解码」中选择信号和协议。";
                    ScheduleLogicDraw();
                }
            }
        }
        catch (Exception ex)
        {
            status = $"采集异常 · 已保存 {session.Saved} 段 · " + ex.Message;
            if (!_exiting && !_closed) Notify(status, InfoBarSeverity.Error);
        }
        finally
        {
            _liveTimer.Stop();
            _preview = null;
            _sampleStop = null;
            _liveSession = null;
            if (!_closed && !_exiting)
            {
                LivePanel.Visibility = Visibility.Collapsed;
                LogicBody.Visibility = ShowFlash(_capture != null);
                LogicEmpty.Visibility = ShowFlash(_capture == null);
                SampleScroll.IsEnabled = true;
                SampleInputs.Opacity = 1;
                SampleStop.IsEnabled = false;
                SampleStart.IsEnabled = SampleNow.IsEnabled = LogicProject.IsEnabled = LogicLink.IsEnabled = LogicOpen.IsEnabled = true;
                SetLogicToolsEnabled(true);
                SampleMessage(status);
            }
        }
    }

    private void ShowLiveFrame()
    {
        if (Interlocked.Exchange(ref _preview, null) is not { } state || _sampleStop == null || _sampleStop.IsCancellationRequested) return;
        LiveHeading.Text = state.Waiting ? "等待触发" : "采集中";
        SampleNow.IsEnabled = state.Waiting;
        string duration = state.Preview is { } latest ? $" · 最近 {latest.Ms(latest.Count):0.###} ms" : "";
        LiveStats.Text = $"已接收 {state.Received:N0} 样点 · {state.Acquired} 段 · 已保存 {state.Saved} 段" + duration;
        if (!_sampleStop.IsCancellationRequested) SampleMessage(LiveHeading.Text + " · " + LiveStats.Text);
        if (state.Preview is not { } cap || LogicLayout.Visibility != Visibility.Visible) return;
        double width = LiveCanvas.ActualWidth - 56, h = LiveCanvas.ActualHeight / cap.Channels.Length;
        if (width < 20 || h < 8) return;
        LiveCanvas.Children.Clear();
        int columns = (int)Math.Min(width, cap.Count);
        for (int i = 0; i < cap.Channels.Length; i++)
        {
            var channel = cap.Channels[i];
            var ink = LogicBrush(channel.Id);
            double hi = h * (i + .22), lo = h * (i + .78);
            var label = new TextBlock { Text = $"D{channel.Id}", Foreground = ink, FontSize = Math.Min(12, h * .65) };
            Canvas.SetTop(label, h * (i + .5) - Math.Min(8, h * .36));
            LiveCanvas.Children.Add(label);
            var line = new Microsoft.UI.Xaml.Shapes.Polyline { Stroke = ink, StrokeThickness = 1.25 };
            var points = new PointCollection();
            bool high = channel.Initial;
            int e = 0;
            points.Add(new(46, high ? hi : lo));
            while (e < channel.Edges.Length)
            {
                long col = channel.Edges[e] * columns / cap.Count;
                double x = 46 + col * width / columns;
                points.Add(new(x, high ? hi : lo));
                points.Add(new(x, high ? lo : hi));
                do { high = !high; e++; } while (e < channel.Edges.Length && channel.Edges[e] * columns / cap.Count == col);
                points.Add(new(x, high ? hi : lo));
            }
            points.Add(new(46 + width, high ? hi : lo));
            line.Points = points;
            LiveCanvas.Children.Add(line);
        }
    }
}
