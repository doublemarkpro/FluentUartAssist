using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly List<(ToggleButton Use, ComboBox When, Grid Trigger)> _samplePins = [];
    private SampleProfile _sampleProfile = SampleProfile.Options[0];
    private CancellationTokenSource? _sampleStop;
    private LogicSession? _liveSession;
    private Task _samplingDrain = Task.CompletedTask;
    private SamplingView? _preview;
    private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private static readonly int[] Depths = [16384, 65536, 262144, 1048576, 4194304, 8388608, 16777216, SampleTiming.MaxDepth];
    private SampleTiming _timing = new(1_000_000, 1048576);
    private int[] _durationDepths = [];
    private int[] _sampleDepths = Depths;
    private bool _loadingSamples;

    private void PrepareSampling()
    {
        if (_samplePins.Count > 0) return;
        for (int i = 0; i < SampleProfile.Options.Length; i++)
        {
            var profile = SampleProfile.Options[i];
            var option = new RadioButton
            {
                MinWidth = 0, FontSize = 13, Padding = new Thickness(6, 0, 0, 0), IsChecked = i == 0,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = $"{profile.Channels} 路 · {profile.Maximum / 1_000_000} MHz"
            };
            Grid.SetRow(option, i / 2);
            Grid.SetColumn(option, i % 2);
            SampleProfiles.Children.Add(option);
            option.Checked += (_, _) => UseSampleProfile(profile);
        }
        CustomLength.ValueChanged += (_, _) => UpdateSampleMode();
        CustomUnit.SelectionChanged += (_, _) => UpdateSampleMode();
        for (int i = 0; i < 16; i++)
        {
            var use = new ToggleButton
            {
                MinWidth = 0, Height = 28, Padding = new Thickness(0), Content = $"CH{i}", FontSize = 11, IsChecked = i < 8,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
            };
            Grid.SetRow(use, i / 8);
            Grid.SetColumn(use, i % 8);
            SamplePins.Children.Add(use);
            if (i % 2 == 0) SampleTriggers.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var when = new ComboBox
            {
                ItemsSource = new[] { "不限", "上升沿", "下降沿", "高电平", "低电平" },
                SelectedIndex = 0, FontSize = 12, Padding = new Thickness(5, 4, 2, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(when, $"CH{i} 触发条件");
            Grid.SetColumn(when, 1);
            row.Children.Add(new TextBlock { Text = $"CH{i}", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(when);
            SampleTriggers.Children.Add(row);
            _samplePins.Add((use, when, row));
            use.Click += (_, _) => UpdateSampleMode();
        }
        _liveTimer.Tick += (_, _) => ShowLiveFrame();
        LiveCanvas.PointerPressed += StartSeriesPan;
        LiveCanvas.PointerMoved += MoveSeriesPan;
        LiveCanvas.PointerReleased += EndSeriesPan;
        LiveCanvas.PointerCaptureLost += EndSeriesPan;
        LiveCanvas.PointerCanceled += EndSeriesPan;
        foreach (var box in new[] { QuickRate, QuickDuration, SampleRateBox, SampleDuration, SampleDepth })
            box.SelectionChanged += SampleModeChanged;
        UseSampleProfile(_sampleProfile, true);
        ScanLogicUsb(this, new());
    }

    private void ShowSampleTiming(bool refreshRates = false)
    {
        bool continuous = SampleMode.SelectedIndex == 2;
        var rates = _sampleProfile.Rates;
        _loadingSamples = true;
        try
        {
            if (refreshRates)
                QuickRate.ItemsSource = SampleRateBox.ItemsSource = rates.Select(r =>
                    r < 1_000_000 ? $"{r / 1000} kHz" : $"{r / 1_000_000} MHz").ToArray();
            QuickRate.SelectedIndex = SampleRateBox.SelectedIndex = Array.IndexOf(rates, _timing.Rate);
            _durationDepths = _timing.Durations(false);
            var segments = _durationDepths.Select(_timing.DurationLabel).ToArray();
            int selected = Array.IndexOf(_durationDepths, _timing.Depth);
            _recordChoices = RecordingPlan.Choices(_timing.Rate);
            var totals = _recordChoices.Select(t => t.Label).ToArray();
            int totalIndex = Array.FindIndex(_recordChoices, t => t.Seconds == _recordSeconds);
            SampleDuration.Header = continuous ? "采集总时长" : "每段时长";
            SampleDuration.ItemsSource = continuous ? totals : segments;
            SampleDuration.SelectedIndex = continuous ? totalIndex : selected;
            var quick = totals.Select(t => "长录 " + t.Replace(" · 16G", ""));
            QuickDuration.ItemsSource = (continuous ? quick : quick.Concat(segments)).ToArray();
            QuickDuration.SelectedIndex = continuous ? totalIndex : totals.Length + selected;
            SampleDepth.Visibility = ShowFlash(!continuous);
            CustomTime.Visibility = ShowFlash(continuous && _recordSeconds == RecordingPlan.Custom);
            _sampleDepths = Depths.Append(_timing.Depth).Distinct().Order().ToArray();
            SampleDepth.ItemsSource = _sampleDepths.Select(SampleTiming.DepthLabel).ToArray();
            SampleDepth.SelectedIndex = Array.IndexOf(_sampleDepths, _timing.Depth);
        }
        finally { _loadingSamples = false; }
    }

    private IEnumerable<LogicPin> EnabledPins() => _samplePins
        .Select((p, i) => p.Use.IsChecked == true ? new LogicPin(i, (LogicCondition)p.When.SelectedIndex) : null)
        .OfType<LogicPin>();

    private void UseSampleProfile(SampleProfile profile, bool initial = false)
    {
        var enabled = EnabledPins().ToArray();
        var keep = profile.Select(enabled, false);
        _sampleProfile = profile;
        _timing = _timing.ChangeRate(initial ? 1_000_000 : profile.Maximum, false);
        ShowSampleTiming(true);
        ApplyPins(keep);
        if (enabled.Length > keep.Length)
            SampleMessage("已停用 " + string.Join("、", enabled.Where(p => !keep.Contains(p.Id)).Select(p => $"CH{p.Id}")) + "，请核对通道。");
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

    private void SelectSamplePins(object sender, RoutedEventArgs args) =>
        ApplyPins((string)((Button)sender).Tag == "all" ? _sampleProfile.Select(EnabledPins(), true) : []);

    private void ApplyPins(int[] pins)
    {
        for (int i = 0; i < _samplePins.Count; i++) _samplePins[i].Use.IsChecked = pins.Contains(i);
        UpdateSampleMode();
    }

    private void SampleMessage(string text)
    {
        SampleState.Text = text;
        ToolTipService.SetToolTip(SampleState, text);
    }

    private void SampleModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loadingSamples || _samplePins.Count == 0 || sender is not ComboBox { SelectedIndex: >= 0 } box) return;
        int index = box.SelectedIndex;
        bool longMode = SampleMode.SelectedIndex == 2;
        int totals = _recordChoices.Length;
        if (box == SampleDepth)
            _timing = new(_timing.Rate, _sampleDepths[index]);
        else if (box == QuickDuration || box == SampleDuration)
        {
            if (longMode || box == QuickDuration && index < totals)
            {
                _recordSeconds = _recordChoices[index].Seconds;
                _loadingSamples = true;
                try { SampleMode.SelectedIndex = 2; }
                finally { _loadingSamples = false; }
                if (_recordSeconds == RecordingPlan.Custom || !longMode) ShowAcquisition();
            }
            else _timing = new(_timing.Rate, _durationDepths[box == QuickDuration ? index - totals : index], true);
        }
        else if (box != SampleMode)
        {
            var before = _timing;
            long rate = _sampleProfile.Rates[index];
            _timing = before.ChangeRate(rate, false);
            if (!longMode && before.KeepDuration && Math.Abs(before.Depth * rate - _timing.Depth * before.Rate) > before.Rate / 2)
                Notify($"受采样深度限制，每段时长已调整为 {_timing.DurationLabel(_timing.Depth)}。", InfoBarSeverity.Informational);
        }
        ShowSampleTiming();
        UpdateSampleMode();
    }

    private int _recordSeconds;
    private (int Seconds, string Label)[] _recordChoices = [];

    private long TargetSamples()
    {
        if (_recordSeconds == RecordingPlan.Reference) return RecordingPlan.ReferenceDepth;
        if (_recordSeconds != RecordingPlan.Custom) return checked(_timing.Rate * _recordSeconds);
        double seconds = CustomLength.Value * (CustomUnit.SelectedIndex switch { 2 => 3600, 1 => 60, _ => 1 });
        if (!double.IsFinite(seconds) || seconds < 1 || seconds > 31536000)
            throw new ArgumentException("自定义时长应为 1 秒至 365 天。");
        return checked((long)Math.Round(seconds * _timing.Rate));
    }

    private void UpdateSampleMode()
    {
        if (_loadingSamples || _samplePins.Count == 0 || SampleRateBox.SelectedIndex < 0 || SampleDepth.SelectedIndex < 0) return;
        bool raw = SampleMode.SelectedIndex == 2;
        int count = _samplePins.Count(p => p.Use.IsChecked == true);
        SampleRepeats.Visibility = ShowFlash(SampleMode.SelectedIndex == 1);
        TriggerHint.Text = raw ? "长时记录忽略触发条件。请在「模式」中选择单次或重复采集。" :
            count == 0 ? "请在「模式」中选择至少一个通道。" : "「开始」使用以下条件。「立即」跳过触发等待。";
        SampleTriggerPanel.Visibility = ShowFlash(!raw && count != 0);
        int pos = 0;
        foreach (var item in _samplePins)
        {
            bool on = item.Use.IsChecked == true;
            item.Use.IsEnabled = on || count < _sampleProfile.Channels;
            item.Trigger.Visibility = ShowFlash(on);
            if (!on) continue;
            Grid.SetRow(item.Trigger, pos / 2);
            Grid.SetColumn(item.Trigger, pos++ % 2);
        }
        SampleCount.Text = $"通道  {count} / {_sampleProfile.Channels}";
        if (SampleState.Text.StartsWith("已停用 ")) SampleMessage("");
        string duration = _timing.DurationLabel(_timing.Depth);
        SampleHint.Text = count == 0 ? "请选择至少一个通道。" :
            (raw ? "自动分段" : $"{duration}/段") + $" · {_timing.Rate * count / 8e6:0.###} MB/s" +
            (count == _sampleProfile.Channels ? " · 已满，取消勾选可换路" : "");
        if (_sampleStop == null) SampleStart.IsEnabled = SampleNow.IsEnabled = count > 0;
        SampleHelp.Text = raw ? "开始和立即均跳过触发，按总时长记录。停止后可回看全程。" :
            $"「立即」停止后可回看全程，另存最后 {duration} 的 DSL。接近 1600 万次跳变时自动停止。长时间采集请用「长时记录」。";
        UpdateRecordingEstimate(count);
    }

    private async void PickSampleFolder(object sender, RoutedEventArgs args)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, ActiveHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null && !_closed && _sampleStop == null)
        {
            SampleFolder.Text = folder.Path;
            ToolTipService.SetToolTip(SampleFolder, folder.Path);
            UpdateSampleMode();
            SavePreferences();
            ReloadStorage();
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
        if (_series != null && _sampleStop == null) { CloseSeries(); ReloadStorage(); return; }
        if (_sampleStop == null) { ClosePausedPreview(); return; }
        if (_sampleStop.IsCancellationRequested) return;
        _liveTimer.Stop();
        LiveHeading.Text = "正在保存波形…";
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
            PrepareSampling();
            if (SampleDevice.SelectedItem is not DsLogic { Image: not null } probe)
                throw new InvalidOperationException("请选择受支持的 DSLogic Plus、Basic 或 U2Basic。");
            bool rolling = now && SampleMode.SelectedIndex != 2;
            int repeat = now ? 0 : SampleMode.SelectedIndex switch { 2 => 0, 1 => checked((int)SampleRepeats.Value), _ => 1 };
            var pins = EnabledPins().Select(p => repeat == 0 ? new LogicPin(p.Id) : p).ToArray();
            bool recording = SampleMode.SelectedIndex == 2;
            var settings = new LogicSampling(_timing.Rate, recording ? RecordingPlan.SegmentDepth(_timing.Rate) : _timing.Depth,
                pins, checked((int)SamplePosition.Value), repeat, SampleCombine.SelectedIndex == 1, SampleVth.Value)
            { RecordingSamples = recording ? TargetSamples() : null };
            settings.Validate();
            _samplingDrain = RunAcquisition(probe, settings, rolling);
        }
        catch (Exception ex)
        {
            ShowAcquisition();
            SampleMessage(ex.Message);
        }
    }

    private async Task RunAcquisition(DsLogic probe, LogicSampling settings, bool rolling)
    {
        using var stop = _sampleStop = new();
        CloseSeries();
        var session = _liveSession = new LogicSession(settings, SampleFolder.Text, rolling);
        StorageChoose.IsEnabled = false;
        SizeLogicToolbar();
        if (LogicAcquire.IsChecked != true) ToggleLogicPane(this, new());
        CloseLogicOverlay();
        _logicSearch.Stop();
        _logicFilterJob?.Cancel();
        string lastFooter = LogicFooter.Text;
        LogicFooter.Text = $"{settings.Rate / 1e6:0.######} MSa/s   ·   {settings.Pins.Length} 通道   ·   正在采集";
        LogicFile.Visibility = Visibility.Collapsed;
        SampleStart.Visibility = Visibility.Collapsed;
        SampleStop.Visibility = Visibility.Visible;
        QuickRate.IsEnabled = QuickDuration.IsEnabled = SampleInputs.IsEnabled = LogicTrigger.IsEnabled = false;
        SampleStart.IsEnabled = LogicProject.IsEnabled = LogicLink.IsEnabled = LogicOpen.IsEnabled = false;
        SampleNow.IsEnabled = settings.Triggered;
        SampleStop.IsEnabled = true;
        LogicMeasure.IsEnabled = LogicDecode.IsEnabled = false;
        LogicBody.Visibility = LogicEmpty.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = Visibility.Visible;
        LiveBusy.IsActive = true;
        LiveStop.Content = "停止";
        LiveHeading.Text = "正在连接 " + probe.Model;
        LiveCanvas.Children.Clear();
        LiveSpan.Text = "";
        LiveAll.IsChecked = session.FullHistory;
        LiveStats.Text = "";
        SampleHelp.Visibility = Visibility.Collapsed;
        _rollingPreview = rolling;
        _shownStrip = null;
        SampleMessage("准备采集…");
        _preview = null;
        _liveTimer.Start();
        string status = "";
        bool installed = false;
        try
        {
            try
            {
                await Task.Run(() => session.RunAsync((sampler, send, tick, token) => DsLogicUsb.Run(probe, settings, sampler, send, tick, token),
                    state => Interlocked.Exchange(ref _preview, state), stop.Token));
                status = session.StoppedCapture is { } trace
                    ? $"已停止 · 全程 {LiveDuration(trace.Count / (double)trace.Rate)} · 可缩放、测量或解码"
                    : session.HistoryOverflow ? "全程超过 1600 万次跳变，已冻结概览。可打开最后一段进行分析。"
                    : session.LastFile == null ? "已停止，尚未收到完整样点。"
                    : $"采集完成 · 已保存 {session.Saved} 段 · 未检测到溢出";
                if (session.LimitReached)
                    status = "全程接近 1600 万次跳变，已自动停止并保留波形。长时间高速采集请用「长时记录」。";
                if (!_exiting && !_closed && (session.LimitReached || session.HistoryOverflow || session.LastFile == null))
                    Notify(status, InfoBarSeverity.Warning);
            }
            catch (Exception ex) when (session.StoppedCapture != null || session.SeriesFile != null && session.Saved > 0)
            {
                status = "采集异常，保留已收到的波形 · " + ex.Message;
                if (!_exiting && !_closed) Notify(status, InfoBarSeverity.Error);
            }
            if (!_exiting && !_closed && session.SeriesFile is string index && session.Saved > 0)
            {
                _liveTimer.Stop();
                var view = _shownStrip is { FullHistory: false } strip ? strip.StoppedView(strip.End) : (LogicViewport?)null;
                await OpenSeries(index, CancellationToken.None, view);
                if (stop.IsCancellationRequested) status = $"已手动停止 · 保存 {session.Saved} 段";
                lastFooter = LogicFooter.Text;
                installed = true;
            }
            else if (!_exiting && !_closed && (session.StoppedCapture != null || session.LastFile != null))
            {
                _liveTimer.Stop();
                LiveHeading.Text = "准备波形…";
                string path = session.StoppedCapture != null ? session.StoppedFile ?? "" : session.LastFile!;
                var cap = session.StoppedCapture ?? await Task.Run(() => LogicCapture.Open(path));
                if (!_exiting && !_closed)
                {
                    SetTimeline(null);
                    InstallCapture(path, cap, LogicReport.Prepare(cap, _logic));
                    installed = true;
                    if (session.StoppedCapture != null && _shownStrip != null)
                        (_left, _right) = _shownStrip.StoppedView(cap.Count);
                    foreach (var pin in settings.Pins) _visiblePins.Add(pin.Id);
                    lastFooter = LogicFooter.Text;
                    ScheduleLogicDraw();
                }
            }
        }
        catch (Exception ex)
        {
            status = $"采集异常 · 已保存 {session.Saved} 段 · " + ex.Message;
            if (!_closed && !_exiting) Notify(status);
            if (!_exiting && !_closed) Notify(status, InfoBarSeverity.Error);
        }
        finally
        {
            _liveTimer.Stop();
            _preview = null;
            _sampleStop = null;
            if (!_closed && !_exiting)
            {
                LiveBusy.IsActive = false;
                SizeLogicToolbar();
                LogicFooter.Text = lastFooter;
                SampleStart.Visibility = Visibility.Visible;
                SampleStop.Visibility = Visibility.Collapsed;
                SampleInputs.IsEnabled = true;
                SampleStop.IsEnabled = false;
                SampleHelp.Visibility = Visibility.Visible;
                LogicLink.IsEnabled = LogicOpen.IsEnabled = true;
                SetLogicToolsEnabled(true);
                ReloadStorage();
                UpdateRecordingEstimate(EnabledPins().Count());
                SampleMessage(status);
                if (_series != null)
                {
                    LogicLink.IsEnabled = false;
                    _liveSession = null;
                }
                else if ((session.HistoryOverflow || !installed) && session.PausedPreview() is { } paused)
                {
                    LogicBody.Visibility = LogicEmpty.Visibility = Visibility.Collapsed;
                    LiveHeading.Text = "已停止 · 波形概览";
                    LiveStop.Content = installed ? "查看末段" : "关闭概览";
                    LiveStats.Text = status;
                    LogicMeasure.IsEnabled = LogicDecode.IsEnabled = LogicLink.IsEnabled = false;
                    DrawLiveStrip(_shownStrip ?? paused);
                }
                else
                {
                    ClearLivePreview();
                    LogicBody.Visibility = ShowFlash(_capture != null);
                    LogicEmpty.Visibility = ShowFlash(_capture == null);
                }
            }
        }
    }
}
