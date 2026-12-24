using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static string RecentFile => LocalFiles.PathFor("recent-workspaces.json");
    private string? _workspacePath;
    private static string[] RecentProjects()
    {
        try { return JsonSerializer.Deserialize<string[]>(File.ReadAllText(RecentFile))?.Where(s => !string.IsNullOrEmpty(s)).Take(6).ToArray() ?? []; }
        catch { return []; }
    }

    private void RememberProject(string path)
    {
        try { LocalFiles.Save(RecentFile, RecentProjects().Prepend(path).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray()); }
        catch (Exception) { /* A read-only recent list must not invalidate a successful save. */ }
    }

    private void WorkspaceMenu(object sender, RoutedEventArgs args)
    {
        var menu = ButtonMenu.Create();
        bool idle = !_changingReplay && !_benchRecording && !AnalysisBusy;
        void Item(string title, RoutedEventHandler click, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
            item.Click += click;
            menu.Items.Add(item);
        }
        Item("联合调试与回放", OpenJoint);
        Item("打开工程…", OpenProject, idle);
        Item("保存工作台工程…", SaveWorkspace, idle);
        if (!idle) Item("请先停止记录或等待任务完成", (_, _) => { }, false);
        if (RecentProjects() is { Length: > 0 } recent)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            foreach (string path in recent)
            {
                var item = new MenuFlyoutItem { Text = Path.GetFileName(path), IsEnabled = idle };
                ToolTipService.SetToolTip(item, path);
                item.Click += async (_, _) => await LoadProjectAsync(path);
                menu.Items.Add(item);
            }
            Item("清除最近工程列表", (_, _) =>
            {
                try { LocalFiles.Save(RecentFile, Array.Empty<string>()); }
                catch (Exception ex) { Notify(ex.Message); }
            });
        }
        menu.ShowAt((FrameworkElement)sender);
    }

    private static string WorkspaceId(ToolTarget target) => target.Pane is ToolPane pane ? "tool:" + pane : target.Page.Name;
    private static BenchWindow WindowInfo(string id, AppWindow app) =>
        new(id, app.Position.X, app.Position.Y, app.Size.Width, app.Size.Height);

    private BenchProject WorkspaceSnapshot(string? sidecar)
    {
        InitializeNetwork();
        EnsureJoint();
        var serial = _options with { PortName = SelectedPort ?? _options.PortName,
            BaudRate = int.TryParse(Baud.Text, out int b) && b > 0 ? b : _options.BaudRate };
        var settings = new BenchConnection(serial, RxEncoding, TxEncoding,
            (LineEnding)(_draftMode == 0 ? Ending.SelectedIndex : _endings[0]), ViewFormat.SelectedItem == ViewHex,
            NetKind, NetHost.Text.Trim(), int.TryParse(NetPort.Text, out int remote) ? remote : 0, NetBind.Text.Trim(),
            int.TryParse(NetBindPort.Text, out int local) ? local : 0, NetTls.IsChecked == true,
            NetFormat.SelectedIndex, NetEnding.SelectedIndex);
        var windows = new List<BenchWindow> { WindowInfo("main", AppWindow) };
        foreach (var w in _floating.Values) windows.Add(WindowInfo(WorkspaceId(w.Target), w.Window.AppWindow));
        if (_networkWindow != null) windows.Add(WindowInfo(NetLayout.Name, _networkWindow.AppWindow));
        var state = new BenchWorkspace(settings, windows.ToArray(), MainPage is { } current ? WorkspaceId(current) : "",
            Dock.Visibility == Visibility.Visible ? _tool.ToString() : null, _serialPlot, _iconOnly, _toolWidth,
            sidecar, _alignment, Linked, _jointStart, _jointEnd, _cursorMs, JointPin?.Id ?? -1, JointMode.SelectedIndex,
            JointSpeed.SelectedIndex, _order.Select(t => t.ToString()).ToArray(), _hidden.Select(t => t.ToString()).ToArray(),
            JointSignal?.Key);
        state.Validate();
        return CurrentProject(true) with { Workspace = state, Version = 2 };
    }

    private async void SaveWorkspace(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || _changingReplay || _benchRecording)
        { Notify("请先停止记录，并等待采集或文件任务结束。"); return; }
        _changingReplay = true;
        StopPlayback();
        try
        {
            string? file = await PickSave(_workspacePath == null ? "工作台" : Path.GetFileNameWithoutExtension(_workspacePath),
                ".fbproj", "FluentBench 工作台工程");
            if (file == null || _closed || AnalysisBusy) return;
            await WriteWorkspace(file);
            if (!_closed) Notify(_replay.Events.Length == 0 ? "工程已保存。未附带收发日志。" :
                "工程已保存。请一并保留同目录的 .fblog 原始日志和引用的仪器文件。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("工程保存失败。" + ex.Message); }
        finally { _changingReplay = false; }
    }

    private async Task WriteWorkspace(string path)
    {
        var replay = _replay;
        // A unique sibling makes an interrupted overwrite safe for the previous project and its log.
        string? sibling = replay.Events.Length == 0 ? null : Path.ChangeExtension(path, $"{Guid.NewGuid():N}.fblog");
        var project = WorkspaceSnapshot(sibling);
        await Task.Run(() =>
        {
            if (sibling != null) replay.Save(sibling, false);
            try { project.Save(path); }
            catch
            {
                if (sibling != null) File.Delete(sibling);
                throw;
            }
        });
        if (_closed) return;
        _workspacePath = path;
        _unsavedReplay = false;
        JointName.Text = Path.GetFileName(path);
        RememberProject(path);
    }

    private void CheckWorkspaceIdle()
    {
        if (_busy || _dataWork != null || _flashTask != null || _sampleStop != null || _networkDialog != null || _benchRecording ||
            _floating.Values.Any(w => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(w.Window.Surface.XamlRoot).Count != 0))
            throw new InvalidOperationException("请等待当前任务结束，并关闭独立窗口中的弹出菜单或对话框。");
    }

    private static void ValidateSources(BenchWorkspace state, LogicCapture? cap, PowerLog? power, BenchReplay replay)
    {
        var a = state.Alignment;
        if (a.LogicMs > (cap?.Ms(cap.Count) ?? 0) + 1e-7 ||
            a.PowerSeconds > (power == null ? 0 : (power.Count - 1) * power.Interval) + 1e-7 ||
            Math.Max(a.SerialMs, a.NetworkMs) > replay.Duration + 1e-7 ||
            state.Channel != -1 && (cap == null || cap.Channels.All(c => c.Id != state.Channel)) ||
            state.Trace != null && (power == null || power.Traces.All(t => t.Key != state.Trace)))
            throw new InvalidDataException("联合参考点或所选通道与文件不匹配。");
    }

    private void ClearLogicSource()
    {
        SampleFailure.IsOpen = false;
        DslResult.IsOpen = false;
        _logicFilterJob?.Cancel();
        CancelLogicClick();
        CloseSeries();
        ClosePausedPreview();
        _capture = null;
        _logic = null;
        _packetReport = null;
        _priorBusRow = null;
        _logicPath = LogicFile.Text = "";
        LogicBody.Visibility = Visibility.Collapsed;
        LogicEmpty.Visibility = Visibility.Visible;
        LogicFooter.Text = "离线分析";
        _byPin.Clear();
        _listed = [];
        _profileIndex = 0;
        _protocolPath = null;
        _importedLogic = null;
    }

    private void PrepareWorkspace(bool logic, bool power)
    {
        StopPlayback();
        EndReorder(false);
        foreach (var entry in _floating.Values.Reverse().ToArray()) RestoreTool(entry);
        if (_networkWindow is { } network)
        {
            network.Host.Children.Remove(NetworkBody);
            NetLayout.Children.Add(NetworkBody);
            CloseNetworkWindow();
        }
        HideWorkspaces();
        CloseDock(this, new());
        _logicFilterJob?.Cancel();
        if (!logic) ClearLogicSource();
        if (!power)
        {
            if (NLive.Visibility == Visibility.Visible) NView(false, true);
            _power = null;
            _measuring = null;
            _m1 = _m2 = null;
            _powerPath = _powerFile = PowerFilename.Text = "";
            PowerBody.Visibility = Visibility.Collapsed;
            PowerEmpty.Visibility = Visibility.Visible;
            PowerFooter.Text = "Keysight N6705  ·  离线分析";
        }
    }

    private static void PositionWindow(AppWindow app, BenchWindow w)
    {
        var area = DisplayArea.GetFromPoint(new(w.X, w.Y), DisplayAreaFallback.Nearest).WorkArea;
        int width = Math.Min(area.Width, Math.Max(420, w.Width)), height = Math.Min(area.Height, Math.Max(480, w.Height));
        int x = Math.Clamp(w.X, area.X, area.X + area.Width - width);
        int y = Math.Clamp(w.Y, area.Y, area.Y + area.Height - height);
        app.MoveAndResize(new(x, y, width, height));
    }

    private void RestoreWorkspace(string path, BenchWorkspace state, BenchReplay replay)
    {
        var options = state.Connection;
        InitializeNetwork();
        if (_session == null)
        {
            _options = options.Serial;
            Ports.SelectedItem = _names.GetValueOrDefault(_options.PortName);
            Baud.Text = _options.BaudRate.ToString();
            Summary.Text = _options.Summary;
            ReceiveCharset.SelectedIndex = (int)options.Receive;
            SendCharset.SelectedIndex = (int)options.Send;
            _endings[0] = (int)options.Ending;
            if (_draftMode == 0) Ending.SelectedIndex = (int)options.Ending;
            ViewFormat.SelectedItem = options.Hex ? ViewHex : ViewText;
            UpdateConnection();
        }
        if (_netCancel == null)
        {
            NetMode.SelectedIndex = (int)options.Mode;
            NetTls.IsChecked = options.Tls;
            NetHost.Text = options.Host;
            NetPort.Text = options.Port.ToString();
            NetBind.Text = options.Bind;
            NetBindPort.Text = options.LocalPort.ToString();
            NetFormat.SelectedIndex = options.NetworkFormat;
            NetEnding.SelectedIndex = options.NetworkEnding;
            NetPassword.Password = NetUser.Text = NetClientId.Text = "";
            UpdateNetworkOptions();
        }
        _iconOnly = state.IconOnly;
        _toolWidth = state.ToolWidth;
        if (state.ToolOrder is { } order)
            _order = RestoreToolOrder(order);
        if (state.HiddenTools is { } hidden) _hidden = DefaultTools.Where(t => hidden.Contains(t.ToString())).ToHashSet();
        BuildRail();
        SizeRail();
        ResizeDock();
        EnsureJoint();
        JointSources(true);
        _jointUpdating = true;
        _replay = replay;
        _unsavedReplay = false;
        _alignment = state.Alignment;
        _pointsAll = replay.Map(_alignment);
        JointMode.SelectedIndex = state.Format;
        JointSpeed.SelectedIndex = state.Speed;
        JointSource.SelectedIndex = JointDirection.SelectedIndex = 0;
        JointQuery.Text = "";
        JointLink.IsChecked = state.Link && (_capture != null || _power != null);
        if (_capture != null && state.Channel >= 0) JointChannel.SelectedIndex = Array.FindIndex(_capture.Channels, c => c.Id == state.Channel);
        if (_power != null && state.Trace != null) JointTrace.SelectedIndex = Array.FindIndex(_power.Traces, t => t.Key == state.Trace);
        _jointUpdating = false;
        _workspacePath = path;
        JointName.Text = Path.GetFileName(path);
        ResetJointRange();
        JointView(state.Start, state.End - state.Start, false);
        _cursorMs = Math.Clamp(state.Cursor, _fullStart, _fullEnd);
        FilterReplay();
        _focusLog = false;
        ShowSerial(false);
        if (Enum.TryParse<ToolPane>(state.Pane, out var pane) && Enum.IsDefined(pane)) ShowTool(pane);
        if (state.Plot) ShowSerial(true);
        var targets = _targets.Values.ToDictionary(WorkspaceId);
        foreach (var w in state.Windows)
        {
            if (w.Id == "main") { PositionWindow(AppWindow, w); continue; }
            if (!targets.TryGetValue(w.Id, out var t)) continue;
            FloatTool(t, null);
            var child = t.Page == NetLayout ? _networkWindow : _floating.GetValueOrDefault(t.Page)?.Window;
            if (child != null) PositionWindow(child.AppWindow, w);
        }
        if (targets.TryGetValue(state.Active, out var active)) active.Show();
        else ShowFallback();
        RestoreWindow(this);
        DrawJoint();
        ScheduleLogicDraw();
        QueuePowerDraw();
        if (_session != null || _netCancel != null)
            Notify("已恢复工程，正在使用的串口或网络连接保留当前参数。", InfoBarSeverity.Informational);
        else Notify("已恢复工程。设备与网络需手动连接。", InfoBarSeverity.Success);
    }
}
