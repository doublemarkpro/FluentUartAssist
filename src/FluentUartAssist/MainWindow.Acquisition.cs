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
    private AcquisitionTiming _timing = new();
    private (int Value, string Label)[] _durationChoices = [];
    private int[] _sampleDepths = Depths;
    private bool _loadingSamples;

    private void PrepareSampling()
    {
        if (_samplePins.Count > 0) return;
        RestoreSampling();
        for (int i = 0; i < SampleProfile.Options.Length; i++)
        {
            var profile = SampleProfile.Options[i];
            var option = new RadioButton
            {
                MinWidth = 0, FontSize = 13, Padding = new Thickness(6, 0, 0, 0), IsChecked = profile == _sampleProfile,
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
        var savedPins = _savedSampling?.ValidProfile() != null ? _savedSampling.Pins : null;
        for (int i = 0; i < 16; i++)
        {
            var saved = savedPins?.FirstOrDefault(p => p.Id == i);
            var use = new ToggleButton
            {
                MinWidth = 0, Height = 28, Padding = new Thickness(0), Content = $"CH{i}", FontSize = 11,
                IsChecked = savedPins == null ? i < 8 : saved != null,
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
                SelectedIndex = (int)(saved?.Condition ?? LogicCondition.Ignore), FontSize = 12, Padding = new Thickness(5, 4, 2, 4),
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
        QuickMode.ItemsSource = Enum.GetNames<AcquisitionMode>();
        SampleMode.ItemsSource = new[] { "Buffer · 缓冲", "Stream · 长录" };
        SampleRepeatMode.SelectionChanged += (_, _) => UpdateSampleMode();
        StreamReference.Click += (_, _) =>
        {
            _timing.FixedReference = StreamReference.IsChecked == true;
            ShowSampleTiming();
            UpdateSampleMode();
        };
        foreach (var box in new[] { QuickMode, SampleMode, QuickRate, QuickDuration, SampleRateBox, SampleDuration, SampleDepth })
            box.SelectionChanged += SampleModeChanged;
        UseSampleProfile(_sampleProfile, true);
        ScanLogicUsb(this, new());
    }

    private void ShowSampleTiming(bool refreshRates = false)
    {
        bool stream = _timing.Streaming;
        var rates = _sampleProfile.Rates;
        _loadingSamples = true;
        try
        {
            if (refreshRates)
                QuickRate.ItemsSource = SampleRateBox.ItemsSource = rates.Select(r =>
                    r < 1_000_000 ? $"{r / 1000} kHz" : $"{r / 1_000_000} MHz").ToArray();
            QuickMode.SelectedIndex = SampleMode.SelectedIndex = (int)_timing.Mode;
            QuickRate.SelectedIndex = SampleRateBox.SelectedIndex = Array.IndexOf(rates, _timing.Rate);
            _durationChoices = _timing.Choices();
            SampleDuration.Header = stream ? "采集总时长" : "每段时长";
            QuickDuration.PlaceholderText = SampleDuration.PlaceholderText = stream ? "16G 样点" : "按深度";
            string durationHint = stream
                ? _timing.FixedReference ? $"16G 样点，约 {RecordingPlan.ReferenceDuration(_timing.Rate)}" : "采集总时长"
                : $"每段 {_timing.Buffer.DurationLabel(_timing.Buffer.Depth)} · {SampleTiming.DepthLabel(_timing.Buffer.Depth)}";
            ToolTipService.SetToolTip(QuickDuration, durationHint);
            ToolTipService.SetToolTip(SampleDuration, durationHint);
            QuickDuration.ItemsSource = SampleDuration.ItemsSource = _durationChoices.Select(c => c.Label).ToArray();
            QuickDuration.SelectedIndex = SampleDuration.SelectedIndex = Array.FindIndex(_durationChoices, c => c.Value == _timing.Duration);
            BufferOptions.Visibility = ShowFlash(!stream);
            StreamReference.Visibility = ShowFlash(stream);
            StreamReference.IsChecked = _timing.FixedReference;
            if (stream) StreamReference.Content = $"固定 16G 样点 · 约 {RecordingPlan.ReferenceDuration(_timing.Rate)}";
            CustomTime.Visibility = ShowFlash(stream && _timing.StreamSeconds == RecordingPlan.Custom);
            if (!stream)
            {
                _sampleDepths = Depths.Append(_timing.Buffer.Depth).Distinct().Order().ToArray();
                SampleDepth.ItemsSource = _sampleDepths.Select(SampleTiming.DepthLabel).ToArray();
                SampleDepth.SelectedIndex = Array.IndexOf(_sampleDepths, _timing.Buffer.Depth);
            }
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
        if (!initial) _timing.ChangeRate(profile.Maximum);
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
        SampleProgress.Visibility = Visibility.Collapsed;
        SampleState.Visibility = Visibility.Visible;
        if (SampleState.Text == text) return;
        SampleState.Text = text;
        ToolTipService.SetToolTip(SampleState, text);
    }

    private void SampleModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loadingSamples || _samplePins.Count == 0 || sender is not ComboBox { SelectedIndex: >= 0 } box) return;
        int index = box.SelectedIndex;
        if (box == QuickMode || box == SampleMode)
        {
            _timing.SelectMode((AcquisitionMode)index, _sampleProfile);
            if (_timing.Streaming)
            {
                if (_restorePane == LogicTrigger) _restorePane = null;
                if (LogicTrigger.IsChecked == true) ShowAcquisition();
            }
        }
        else if (box == SampleDepth)
            _timing.SelectDepth(_sampleDepths[index]);
        else if (box == QuickDuration || box == SampleDuration)
        {
            _timing.Duration = _durationChoices[index].Value;
            if (_timing.Streaming && _timing.StreamSeconds == RecordingPlan.Custom) ShowAcquisition();
        }
        else
        {
            var before = _timing.Buffer;
            long rate = _sampleProfile.Rates[index];
            _timing.ChangeRate(rate);
            var after = _timing.Buffer;
            if (!_timing.Streaming && before.KeepDuration && Math.Abs(before.Depth * rate - after.Depth * before.Rate) > before.Rate / 2)
                Notify($"受采样深度限制，每段时长已调整为 {after.DurationLabel(after.Depth)}。", InfoBarSeverity.Informational);
        }
        ShowSampleTiming();
        UpdateSampleMode();
    }

    private double CustomSeconds => CustomLength.Value * (CustomUnit.SelectedIndex switch { 2 => 3600, 1 => 60, _ => 1 });

    private void UpdateSampleMode()
    {
        if (_loadingSamples || _samplePins.Count == 0 || SampleRateBox.SelectedIndex < 0) return;
        bool stream = _timing.Streaming;
        int count = _samplePins.Count(p => p.Use.IsChecked == true);
        SampleRepeats.Visibility = ShowFlash(!stream && SampleRepeatMode.SelectedIndex == 1);
        LogicTrigger.IsEnabled = !stream && QuickMode.IsEnabled;
        TriggerHint.Text = count == 0 ? "请在「选项」中选择至少一个通道。" : "「开始」使用以下条件。「立即」跳过触发等待。";
        SampleTriggerPanel.Visibility = ShowFlash(!stream && count != 0);
        ToolTipService.SetToolTip(SampleStart, stream ? "按总时长分段写入磁盘" : "按当前触发条件和采集次数采集");
        ToolTipService.SetToolTip(SampleNow, stream ? "立即开始长时记录，按总时长停止" : "立即滚动采集，等待触发时可强制触发");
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
        string duration = _timing.Buffer.DurationLabel(_timing.Buffer.Depth);
        SampleHint.Text = count == 0 ? "请选择至少一个通道。" :
            (stream ? "自动分段" : $"{duration}/段") + $" · {_timing.Rate * count / 8e6:0.###} MB/s" +
            (count == _sampleProfile.Channels ? " · 通道已选满" : "");
        if (_sampleStop == null) SampleStart.IsEnabled = SampleNow.IsEnabled = count > 0;
        SampleHelp.Text = stream ? "「开始」和「立即」均跳过触发，按总时长分段写入磁盘。停止后可回看全程。" :
            $"「立即」可回看全程，另存最后 {duration} 的 DSL。接近 1600 万次跳变时自动停止。长录请选 Stream。";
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

    private void ShowSampleFailure(int saved, string reason, string? journal)
    {
        SampleFailure.Title = saved > 0 ? $"采集异常 · 已保存 {saved} 段" : "采集异常";
        SampleFailure.Message = reason;
        SampleFailureLog.Tag = journal;
        SampleFailureLog.Visibility = ShowFlash(File.Exists(journal));
        SampleFailure.IsOpen = true;
    }

    private async void OpenSampleJournal(object sender, RoutedEventArgs args)
    {
        string? path = ReferenceEquals(sender, SampleFailureLog) ? SampleFailureLog.Tag as string : Path.ChangeExtension(_series?.Path, ".txt");
        try
        {
            if (path == null || !File.Exists(path)) throw new IOException("未找到本次采集的日志文件。");
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            if (!await Windows.System.Launcher.LaunchFileAsync(file)) Notify($"请使用文本编辑器打开 {path}");
        }
        catch (Exception ex) { Notify("无法打开采集日志。" + ex.Message); }
    }

    private void StopAcquisition(object sender, RoutedEventArgs args)
    {
        if (_sampleStop == null) { ClosePausedPreview(); return; }
        if (_sampleStop.IsCancellationRequested) return;
        _liveTimer.Stop();
        LiveHeading.Text = "正在保存波形…";
        SampleStop.IsEnabled = LiveStop.IsEnabled = SampleNow.IsEnabled = false;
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
            bool rolling = now && !_timing.Streaming;
            bool triggeredMode = !now && !_timing.Streaming;
            int repeat = triggeredMode && SampleRepeatMode.SelectedIndex == 1 ? checked((int)SampleRepeats.Value) : 1;
            var settings = _timing.CreateSampling(EnabledPins(), now, repeat, triggeredMode ? checked((int)SamplePosition.Value) : 0,
                SampleCombine.SelectedIndex == 1, SampleVth.Value, CustomSeconds);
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
        SampleFailure.IsOpen = false;
        DslResult.IsOpen = false;
        using var stop = _sampleStop = new();
        CancelSeriesRead();
        var session = _liveSession = new LogicSession(settings, SampleFolder.Text, rolling);
        StorageChoose.IsEnabled = false;
        SizeLogicToolbar();
        if (LogicAcquire.IsChecked != true) ToggleLogicPane(this, new());
        CloseLogicOverlay();
        _logicSearch.Stop();
        _logicFilterJob?.Cancel();
        string lastFooter = LogicFooter.Text;
        string previousSize = WaveStorage.Text;
        _sizeEstimate?.Cancel();
        if (_currentDslEstimate != null)
        {
            _currentDslEstimate = null;
            UpdateRecordingEstimate(EnabledPins().Count());
        }
        ShowStorageSize(session.Plan != null ? "已写入分段 0 B" : "");
        LogicFooter.Text = $"{settings.Rate / 1e6:0.######} MSa/s   ·   {settings.Pins.Length} 通道   ·   正在采集";
        LogicFile.Visibility = Visibility.Collapsed;
        SampleStart.Visibility = Visibility.Collapsed;
        SampleStop.Visibility = Visibility.Visible;
        QuickMode.IsEnabled = QuickRate.IsEnabled = QuickDuration.IsEnabled = SampleInputs.IsEnabled = LogicTrigger.IsEnabled = false;
        SampleStart.IsEnabled = LogicProject.IsEnabled = LogicLink.IsEnabled = LogicOpen.IsEnabled = false;
        SampleNow.IsEnabled = settings.Triggered;
        SetConnectionStyle(SampleStop, true);
        SetConnectionStyle(LiveStop, true);
        SampleStop.IsEnabled = LiveStop.IsEnabled = true;
        LogicMeasure.IsEnabled = LogicDecode.IsEnabled = false;
        LogicBody.Visibility = LogicEmpty.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = Visibility.Visible;
        LiveBusy.IsActive = true;
        LiveStop.Content = "停止";
        LiveHeading.Text = "正在连接 " + probe.Model;
        LiveCanvas.Children.Clear();
        LiveSpan.Text = "";
        LiveAll.IsChecked = session.FullHistory;
        SampleHelp.Visibility = Visibility.Collapsed;
        _shownStrip = null;
        BeginLiveMetrics(session.Plan, rolling);
        _preview = null;
        _liveTimer.Start();
        string status = "";
        string? failure = null;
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
                    status = "全程接近 1600 万次跳变，已自动停止并保留波形。长时间高速采集请用 Stream。";
                if (!_exiting && !_closed && (session.LimitReached || session.HistoryOverflow || session.LastFile == null))
                    Notify(status, InfoBarSeverity.Warning);
            }
            catch (Exception ex) when (session.StoppedCapture != null || session.SeriesFile != null && session.Saved > 0)
            {
                failure = ex.Message;
            }
            var origin = failure == null ? CaptureOrigin.Acquisition : CaptureOrigin.Interrupted;
            if (!_exiting && !_closed && session.SeriesFile is string index && session.Saved > 0)
            {
                _liveTimer.Stop();
                var view = _shownStrip is { FullHistory: false } strip ? strip.StoppedView(strip.End) : (LogicViewport?)null;
                await OpenSeries(index, CancellationToken.None, view, origin);
                if (failure == null && stop.IsCancellationRequested) status = $"已手动停止 · 保存 {session.Saved} 段";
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
                    InstallCapture(path, cap, LogicReport.Prepare(cap, _logic), origin: origin);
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
            failure = failure == null ? ex.Message : failure + " 读取已保存波形失败。" + ex.Message;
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
                if (!installed) ShowStorageSize(previousSize);
                SampleStart.Visibility = Visibility.Visible;
                SampleStop.Visibility = Visibility.Collapsed;
                SampleInputs.IsEnabled = true;
                SampleStop.IsEnabled = false;
                SampleHelp.Visibility = Visibility.Visible;
                LogicLink.IsEnabled = LogicOpen.IsEnabled = true;
                SetLogicToolsEnabled(true);
                ReloadStorage();
                UpdateRecordingEstimate(EnabledPins().Count());
                if (failure != null)
                {
                    ShowSampleFailure(session.Saved, failure, session.Journal);
                    status = SampleFailure.Title + " · " + failure;
                }
                SampleMessage(status);
                if ((session.HistoryOverflow || !installed) && session.PausedPreview() is { } paused)
                {
                    LogicBody.Visibility = LogicEmpty.Visibility = Visibility.Collapsed;
                    LiveHeading.Text = "已停止 · 波形概览";
                    SetConnectionStyle(LiveStop, false);
                    LiveStop.IsEnabled = true;
                    LiveStop.Content = installed ? "查看末段" : "关闭概览";
                    LiveMetrics.Visibility = Visibility.Collapsed;
                    LiveStats.Visibility = Visibility.Visible;
                    LiveStats.Text = status;
                    LogicMeasure.IsEnabled = LogicDecode.IsEnabled = LogicLink.IsEnabled = false;
                    DrawLiveStrip(_shownStrip ?? paused);
                }
                else
                {
                    ClearLivePreview();
                    LogicBody.Visibility = ShowFlash(_capture != null);
                    LogicEmpty.Visibility = ShowFlash(_capture == null);
                    ScheduleLogicDraw();
                }
            }
        }
    }
}
