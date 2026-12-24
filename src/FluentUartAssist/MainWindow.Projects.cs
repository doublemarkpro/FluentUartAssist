using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _projectJob;
    private bool _projectBusy => _projectJob != null;

    private void ShowProjects(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy) { Notify("请等待当前分析任务完成。", InfoBarSeverity.Informational); return; }
        bool logic = ReferenceEquals(sender, LogicProject);
        var menu = ButtonMenu.Create();
        void Item(string text, RoutedEventHandler handler, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            item.Click += handler;
            menu.Items.Add(item);
        }
        if (logic)
        {
            Item("打开波形或长时记录…", OpenCapture);
            bool ready = _capture != null && _liveSession == null;
            Item("另存为 DSL…", (_, _) => SaveLogicDsl("全程", new(0, _capture!.Count)), ready);
            if (ready && _freshStream != null && _series == _freshStream)
            {
                var clean = new ToggleMenuFlyoutItem
                {
                    Text = "另存全程后自动清理分段缓存", IsChecked = CleanStreamCache.IsChecked == true
                };
                clean.Click += (_, _) =>
                {
                    CleanStreamCache.IsChecked = clean.IsChecked;
                    SavePreferences();
                };
                menu.Items.Add(clean);
            }
            if (ready && CurrentView.Width < _capture!.Count)
                Item("导出当前视窗为 DSL…", (_, _) => SaveLogicDsl("视窗", CurrentView));
            if (ready && HasLogicSelection)
                Item("导出选区为 DSL…", (_, _) => SaveLogicDsl("选区", new(_a, _b)));
            if (_series != null)
            {
                Item("查看采集日志", OpenSampleJournal, File.Exists(Path.ChangeExtension(_series.Path, ".txt")));
                Item("关闭长时记录", (_, _) =>
                {
                    if (AnalysisBusy || _series == null) return;
                    SetTimeline(null);
                    ToggleLogicPane(this, new());
                    ClearLogicSource();
                    SetLogicToolsEnabled(true);
                    JointSources();
                    ReloadStorage();
                });
            }
            Item("打开采集文件夹", (_, _) => { PrepareSampling(); BrowseSamples(this, new()); });
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        Item("打开工程…", OpenProject);
        Item("保存工作台工程…", SaveWorkspace);
        Item("联合调试与回放", OpenJoint);
        bool power = PowerLayout.Visibility == Visibility.Visible && PowerLayout.XamlRoot == ActiveRoot.XamlRoot;
        Item(_timeline == null ? "保存当前分析为工程…" : "保存联合分析工程…", SaveProject,
            power ? _power != null && (_timeline == null || _series == null) : _capture != null && _series == null);
        menu.Items.Add(new MenuFlyoutSeparator());
        if (_timeline != null)
        {
            if (power) Item("查看联合波形", OpenLogic);
            else Item("电源测量详情", OpenPower);
            Item("调整同步参考点…", ConfigureLink);
            Item("解除时间联动", Unlink);
        }
        else Item("设置同步参考点…", ConfigureLink);
        menu.ShowAt((FrameworkElement)sender);
    }

    private BenchProject CurrentProject(bool all = false)
    {
        bool power = PowerLayout.Visibility == Visibility.Visible && PowerLayout.XamlRoot == ActiveRoot.XamlRoot;
        LogicSetup? logic = null;
        PowerSetup? meter = null;
        if ((all || !power || _timeline != null) && _capture is { } cap && _logic is { } r)
        {
            if (_series != null) throw new InvalidOperationException("工程暂不支持引用长时记录。可将当前视窗导出为 DSL 并打开，再保存工程。");
            if (_logicPath.Length == 0) throw new InvalidOperationException("当前波形未成功保存，无法在工程中引用。");
            var plan = r.Plan;
            if (_profileIndex == 2 && _protocolPath == null) throw new InvalidOperationException("请重新打开本地协议包。");
            logic = new(_logicPath, cap.Rate, cap.Count, plan.Buses, VisibleLogicPins.ToArray(),
                _left, _right, _a, _b, _rangeStart, _rangeEnd, LogicSnap.IsChecked == true, LogicFormat,
                _profileIndex == 2 ? _protocolPath : null, _profileIndex == 1, plan.Mixed,
                plan.Tx, plan.Rx, plan.TimeoutMs, plan.GapChars, plan.SplitLines, r.Field, _logicOrder,
                new(_channelStyles.Values.ToArray(), _waveSplit, _timeMarks, _listShare, _drawerWidth), r.Pending);
        }
        if ((all || power || _timeline != null) && _power is { } log && _measuring is { } trace)
            meter = new(_powerPath, log.Count, log.Interval, trace.Key, _powerHidden.ToArray(),
                _powerFirst, _powerLast, _m1, _m2, _powerY, PowerPeaks.IsChecked == true,
                PowerMode.SelectedIndex, log.Traces.FirstOrDefault(t => t.FixedVoltage != null)?.FixedVoltage);
        return new(logic, meter, _timeline?.Reference, power, WaveExpand.IsChecked == true);
    }

    private async void SaveProject(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy) return;
        try
        {
            var project = CurrentProject();
            var path = await PickSave("FluentBench 分析工程", ".fbproj", "FluentBench 分析工程");
            if (_closed || path == null) return;
            project.Save(path);
            Notify("已保存工程。仅记录本地文件路径和分析设置，请保留原文件。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("保存工程失败。" + ex.Message); }
    }

    private async void OpenProject(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy) return;
        try
        {
            string? path = await PickOpen(".fbproj");
            if (path != null && !_closed) await LoadProjectAsync(path);
        }
        catch (Exception ex) { Notify("打开工程失败。" + ex.Message); }
    }

    private async Task LoadProjectAsync(string path)
    {
        if (_nStop != null || _nBusy) { Notify("请先结束电源仪器操作。"); return; }
        if (_closed || AnalysisBusy || _benchRecording || _changingReplay) return;
        using var job = _projectJob = new();
        var token = job.Token;
        NMode.IsEnabled = NLive.IsHitTestVisible = NToolbar.IsHitTestVisible =
            LogicBody.IsHitTestVisible = PowerBody.IsHitTestVisible = LogicOpen.IsEnabled = PowerOpen.IsEnabled =
            PowerLink.IsEnabled = LogicLink.IsEnabled = false;
        SetLogicToolsEnabled(false);
        PowerProgress.Visibility = LogicProgress.Visibility = Visibility.Visible;
        PowerActivity.Text = LogicBusy.Text = "恢复分析工程";
        Notice.IsOpen = false;
        try
        {
            var project = BenchProject.Read(path);
            if (project.Workspace != null)
            {
                CheckWorkspaceIdle();
                if (!await ReplaceReplay()) return;
            }
            var s = project.Logic;
            var p = project.Power;
            var session = s?.SessionRule == true ? SessionProtocol() : null;
            // Prepare the complete pair before replacing either active document.
            var data = await Task.Run(() =>
            {
                var cap = s == null ? null : LogicCapture.Open(s.File, token);
                var report = s?.Decode(cap!, session, token);
                var log = p == null ? null : PowerLog.Open(p.File, token);
                if (p?.Voltage != null) log = log!.WithVoltage(p.Voltage, token);
                var trace = p?.Validate(log!);
                var link = project.Reference is { } reference
                    ? new BenchTimeline(cap!.Rate, cap.Count, log!.Interval, log.Count, reference) : null;
                if (link != null && link.PowerRange(0, link.Samples) == null)
                    throw new InvalidDataException("同步区间内没有电源采样点。");
                var replay = project.Workspace?.LogFile is string journal ? BenchReplay.Read(journal) : new BenchReplay([]);
                if (project.Workspace is { } workspace) ValidateSources(workspace, cap, log, replay);
                return (cap, report, log, trace, link, replay);
            }, token);
            token.ThrowIfCancellationRequested();
            if (project.Workspace != null)
            {
                CheckWorkspaceIdle();
                PrepareWorkspace(s != null, p != null);
            }
            SetTimeline(null);
            if (s != null)
            {
                EnsureLogic();
                InstallCapture(s.File, data.cap!, data.report!, s.Presentation);
                if (s.ChannelOrder != null) _logicOrder = s.ChannelOrder;
                _visiblePins.Clear();
                _visiblePins.UnionWith(s.Visible);
                _profileIndex = s.SessionRule ? 1 : s.ProtocolFile != null ? 2 : s.ManualField != null ? 3 : 0;
                _protocolPath = s.ProtocolFile;
                _importedLogic = s.ProtocolFile == null ? null : data.report!.Plan.Protocol;
                (_left, _right, _a, _b) = (s.Left, s.Right, s.A, s.B);
                (_rangeStart, _rangeEnd) = (s.RangeStart, s.RangeEnd);
                LogicSnap.IsChecked = s.Snap;
                LogicView.SelectedIndex = (int)s.Display;
                ShowBounds();
                ListLogic();
            }
            if (p != null)
            {
                EnsurePower();
                InstallPower(p.File, data.log!);
                _powerHidden.UnionWith(p.Hidden);
                _powerY = p.Magnification;
                PowerPeaks.IsChecked = p.Peaks && data.log!.HasPeaks;
                PowerMode.SelectedIndex = p.Mode;
                SelectPowerTrace(data.trace!);
            }
            SetTimeline(data.link);
            if (s != null && project.ExpandWaves) SetWaveExpanded(true);
            if (p != null) (_powerFirst, _powerLast, _m1, _m2) = (p.First, p.Last, p.M1, p.M2);
            if (project.Workspace is { } state) RestoreWorkspace(path, state, data.replay);
            else if (s == null || p != null && project.PowerPage) OpenPower(this, new());
            else OpenLogic(this, new());
            if (project.Workspace == null) JointSources();
            RememberProject(path);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) { Notify("无法恢复工程。" + ex.Message); }
        finally
        {
            _projectJob = null;
            if (!_closed)
            {
                PowerProgress.Visibility = LogicProgress.Visibility = Visibility.Collapsed;
                NMode.IsEnabled = NLive.IsHitTestVisible = NToolbar.IsHitTestVisible =
                    LogicBody.IsHitTestVisible = PowerBody.IsHitTestVisible = LogicOpen.IsEnabled = PowerOpen.IsEnabled =
                    PowerLink.IsEnabled = LogicLink.IsEnabled = true;
                SetLogicToolsEnabled(true);
                PowerExport.IsEnabled = _power != null;
                PowerCopy.IsEnabled = HasMarkers;
            }
        }
    }
}
