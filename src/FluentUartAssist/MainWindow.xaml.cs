using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using FluentUartAssist.Core;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow : Window
{
    private readonly TerminalViewModel _vm = new();
    private readonly Stopwatch _elapsed = new();
    private readonly DispatcherTimer _display = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer _devices = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly string[] _drafts = ["", ""];
    private readonly int[] _endings = [0, 0];
    private SerialSession? _session;
    private PortOptions _options = new("");
    private Packet _packet = new([], "", null);
    private int _draftMode;
    private bool _ready, _busy, _sending, _closed, _refreshing, _saving;
    private LogState? _lastState;
    private string[]? _knownPorts;
    private bool _scrolling, _changingLine;
    private ScrollViewer? _logScroll;
    private bool _scrollPending;
    private Dictionary<string, string> _names = [];
    private readonly string _settingsPath;
    private string? SelectedPort => Ports.SelectedItem is string label
        ? _names.FirstOrDefault(pair => pair.Value == label).Key : null;
    private Charset TxEncoding => (Charset)SendCharset.SelectedIndex;
    private Charset RxEncoding => (Charset)ReceiveCharset.SelectedIndex;

    internal MainWindow(SessionGroup<MainWindow> windows, MainWindow? source = null)
    {
        InitializeComponent();
        _windows = windows;
        _slot = windows.Add(this);
        _settingsPath = LocalFiles.PathFor(SessionGroup<MainWindow>.SettingsFile(_slot));
        var saved = source != null && !File.Exists(_settingsPath)
            ? new Preferences { Terminal = source._style, Theme = (int)source.Root.RequestedTheme }
            : Preferences.Load(_settingsPath);
        _sessionName = saved.SessionName;
        _launchFrom = source?.AppWindow.Id;
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        SetTitleBar(TitleDrag);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.ico"));
        VersionLabel.Text = "v" + Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        LoadLayout(saved);
        InitializePageOrder(saved);
        _style = saved.Terminal;
        DateStyle.SelectedIndex = _style.FullDate ? 0 : 1;
        _captureFolder = saved.CaptureFolder;
        _savedSampling = saved.Sampling;
        _samplingNames = saved.SamplingNames ?? [];
        _savedDecoders = saved.Decoders;
        CleanStreamCache.IsChecked = saved.CleanStreamAfterSave;
        _lastDslSize = saved.LastDslSize;
        InitializeStorage(saved.LogicFolder, saved.Retention);
        CaptureMode.ItemsSource = CaptureLabels;
        CaptureMode.SelectedIndex = (int)saved.CaptureMode;
        UpdateCaptureSettings();
        _appearance = source?._appearance ?? AppearanceOptions.Load(AppearancePath);
        InstallAccent();
        ApplyFont();
        Records.Document.UndoLimit = 0;
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(TerminalShortcuts), true);
        _options = saved.Port;
        Summary.Text = _options.Summary;
        string savedBaud = _options.BaudRate.ToString(CultureInfo.InvariantCulture);
        string[] baudRates = ["1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600", "1000000", "2000000"];
        if (!baudRates.Contains(savedBaud)) baudRates = [.. baudRates, savedBaud];
        Baud.ItemsSource = baudRates;
        Baud.SelectedIndex = Array.IndexOf(baudRates, savedBaud);
        ReceiveCharset.SelectedIndex = (int)saved.Receive;
        SendCharset.SelectedIndex = (int)saved.Send;
        Ending.SelectedIndex = (int)saved.TextEnding;
        Timestamp.IsChecked = saved.Timestamp;
        Root.RequestedTheme = (ElementTheme)saved.Theme;
        ViewFormat.SelectedItem = saved.HexView ? ViewHex : ViewText;
        Reformat();
        _display.Tick += (_, _) => Tick();
        _devices.Tick += RefreshPorts;
        _plotTimer.Tick += (_, _) => RefreshPlot();
        AppWindow.Closing += ClosingWindow;
        Closed += OnClosed;
        _ready = true;
        ApplyTheme();
        UpdateSessionLabels();
        // Loaded runs after the first frame. Size the hidden HWND before its first activation.
        PositionBeforeShow(source?.Root.XamlRoot?.RasterizationScale ??
            Math.Max(1, GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private void PositionBeforeShow(double scale)
    {
        var area = DisplayArea.GetFromWindowId(_launchFrom ?? AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min((int)(1180 * scale), area.Width - 32);
        int height = Math.Min((int)(840 * scale), area.Height - 32);
        int offset = (int)(28 * scale) * ((_slot - 1) % 5);
        AppWindow.MoveAndResize(new(area.X + Math.Min(area.Width - width, (area.Width - width) / 2 + offset),
            area.Y + Math.Min(area.Height - height, (area.Height - height) / 2 + offset), width, height));
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        SetMinimumSize();
        Root.XamlRoot.Changed += (_, _) =>
        {
            SetMinimumSize();
            ScheduleLogicDraw();
        };
        Root.SizeChanged += (_, _) => { SizeRail(); UpdateHeader(); };
        InitializeToolWindows();
        InitializeFileDrops();
        InitializeTerminal();
        InitializeLibrary();
        BuildRail();
        InitializeBus();
        InitializeSlave();
        RefreshPorts(this, null);
        UpdateConnection();
        ValidateDraft();
        RenderStatus();
        _display.Start();
        _devices.Start();
        StartRetentionSchedule();
        // The first tab stop is the session menu. Start in the composer without hiding keyboard focus cues.
        Draft.Focus(FocusState.Programmatic);
        InitializeUpdates();
        var files = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (_slot == 1 && _launchFrom == null && files.Length > 0 &&
            files.All(Drawings.DrawingFiles.SupportsLaunch) && files.All(File.Exists))
        {
            OpenGerber(this, new());
            _ = LoadGerber(files);
        }
        else if (_slot == 1 && _launchFrom == null && files is [var path] && File.Exists(path))
        {
            if (path.EndsWith(".dlog", StringComparison.OrdinalIgnoreCase))
            {
                OpenPower(this, new());
                _ = LoadPowerAsync(path);
            }
            else if (path.EndsWith(LogicSeries.Extension, StringComparison.OrdinalIgnoreCase))
            {
                OpenLogic(this, new());
                _ = OpenLogicFile(path);
            }
            else if (path.EndsWith(".fblog", StringComparison.OrdinalIgnoreCase))
            {
                OpenJoint(this, new());
                _ = ReadReplay(path);
            }
            else if (path.EndsWith(".fbproj", StringComparison.OrdinalIgnoreCase))
            {
                OpenLogic(this, new());
                _ = LoadProjectAsync(path);
            }
        }
    }

    private void SetMinimumSize()
    {
        if (_closed || Root.XamlRoot is null || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        double scale = Root.XamlRoot.RasterizationScale;
        double height = AppWindow.TitleBar.Height / scale;
        if (height > 0 && Math.Abs(Root.RowDefinitions[0].Height.Value - height) > .01)
            Root.RowDefinitions[0].Height = new GridLength(height);
        presenter.PreferredMinimumWidth = (int)(MinimumWidth * scale);
        presenter.PreferredMinimumHeight = (int)(645 * scale);
    }

    private static ScrollViewer? FindScroll(DependencyObject node)
    {
        if (node is ScrollViewer view) return view;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindScroll(VisualTreeHelper.GetChild(node, i)) is { } result) return result;
        return null;
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        SaveFlashProfiles();
        ResetJLinkCatalog();
        SavePreferences();
        _closed = true;
        DisposeLyLink();
        _nRefresh.Stop();
        _nDevice?.Dispose();
        _gerberLoad?.Cancel();
        _gerberDrawing?.Cancel();
        foreach (TabViewItem item in DrawingTabs.TabItems)
            if (item.Tag is DrawingTab { Document: { } document }) _ = document.DisposeAsync();
        _diskTimer.Stop();
        _retentionTimer.Stop();
        _retentionScan?.Cancel();
        _storageScan?.Cancel();
        CloseSeries();
        foreach (var drop in _fileDrops.Values) drop.Dispose();
        _benchSearch?.Cancel();
        if (_benchRecording) _benchRecorder.Stop();
        _logicJob?.Cancel();
        _logicSearch.Stop();
        _logicFilterJob?.Cancel();
        _powerJob?.Cancel();
        _projectJob?.Cancel();
        CancelLogicClick();
        EndChannelMove(false);
        CloseToolWindows();
        CloseNetworkWindow();
        await StopSlave();
        EndReorder(false);
        _vm.Log.DataAvailable -= QueueLogRefresh;
        _logTimer?.Stop();
        _layoutTimer?.Stop();
        _tcp?.Dispose();
        _updateTask?.Cancel();
        _job?.Cancel();
        _display.Stop();
        _devices.Stop();
        _plotTimer.Stop();
        _sessionRows.Clear();
        SessionList.Children.Clear();
        if (_session is { } session) await session.DisposeAsync();
        _windows.Remove(this);
        UpdateSessionLabels();
    }

    private void SavePreferences()
    {
        int baud = int.TryParse(Baud.Text, out var speed) && speed > 0 ? speed : _options.BaudRate;
        var prefs = new Preferences
        {
            SessionName = _sessionName,
            LogicFolder = SampleFolder.Text,
            Retention = _retention,
            CleanStreamAfterSave = CleanStreamCache.IsChecked == true, LastDslSize = _lastDslSize,
            Sampling = SamplingPreferences(), Decoders = _savedDecoders,
            SamplingNames = _samplingNames.Count == 0 ? null : _samplingNames,
            CaptureFolder = _captureFolder, CaptureMode = (CaptureFormat)CaptureMode.SelectedIndex,
            IconOnly = _iconOnly, PageOrder = string.Join(",", _pageOrder),
            ToolWidth = _toolWidth, ToolOrder = string.Join(",", _order),
            HiddenTools = string.Join(",", _hidden),
            Port = _options with { PortName = SelectedPort ?? _options.PortName, BaudRate = baud },
            Terminal = _style,
            Receive = RxEncoding, Send = TxEncoding, Timestamp = Timestamp.IsChecked == true,
            Theme = (int)Root.RequestedTheme, HexView = ViewFormat.SelectedItem == ViewHex,
            TextEnding = (LineEnding)(_draftMode == 0 ? Ending.SelectedIndex : _endings[0])
        };
        try { LocalFiles.Save(_settingsPath, prefs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { if (!_closed) Notify("参数无法保存。" + ex.Message); }
    }

    private void ThemeChanged(FrameworkElement sender, object args)
    {
        if (_ready && !_applyingAccent) ApplyTheme();
    }

    private void ToggleTheme(object sender, RoutedEventArgs args) =>
        Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;

    private void ApplyTheme()
    {
        EndReorder(false);
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        ApplyTrafficColors(dark);
        ApplyNetworkTheme();
        foreach (var tool in _floating.Values) ApplyFloatingTheme(tool.Window);
        ThemeIcon.Glyph = dark ? "\uE706" : "\uE708";
        var title = AppWindow.TitleBar;
        title.ButtonBackgroundColor = Colors.Transparent;
        title.ButtonInactiveBackgroundColor = Colors.Transparent;
        title.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        title.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24, 128, 128, 128);
        title.ButtonHoverForegroundColor = title.ButtonForegroundColor;
        if (_onPlot) DrawPlot();
        DrawJoint();
        RefreshChannelInk();
        RefreshFlashInk();
        if (MeasurePane.Visibility == Visibility.Visible) BuildMeasureRows();
        if (LogicLayout.Visibility == Visibility.Visible) ScheduleLogicDraw();
        if (PowerLayout.Visibility == Visibility.Visible) RefreshPowerTheme();
        if (_offline != null && WireLayout.Visibility == Visibility.Visible) DrawWire();
        if (_busReady && TrendView.Visibility == Visibility.Visible) DrawTrace();
        if (_ready && SettingsLayout.Visibility == Visibility.Visible) ThemeChoice.SelectedIndex = (int)Root.RequestedTheme;
        if (_vm.Length > 0) Reformat();
    }

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        if (_closed) return;
        if (_activeTool is { } tool && !_exiting)
        {
            tool.ShowMessage(message, severity);
            return;
        }
        TimedNotice.Show(Notice, severity, message);
    }

    private async void RefreshPorts(object? sender, object? args)
    {
        if (_refreshing || _closed || _exiting) return;
        _refreshing = true;
        try
        {
            var names = await Task.Run(PortOptions.Available);
            if (_closed || _exiting) return;
            if (_knownPorts == null || !names.SequenceEqual(_knownPorts) || ReferenceEquals(sender, Refresh))
            {
                var details = await Task.Run(() => PortNames.Read(names));
                if (_closed || _exiting) return;
                string? previous = SelectedPort ?? _options.PortName;
                _knownPorts = names;
                _names = details;
                Ports.ItemsSource = details.Values.ToArray();
                Ports.SelectedItem = details.GetValueOrDefault(previous)
                    ?? (previous.Length == 0 && names.Length == 1 && _windows.Owner(names[0]) == null ? details[names[0]] : null);
                UpdateConnection();
            }
            if (!_busy && _session is { Options.IsLocal: false } live && !names.Contains(live.Options.PortName))
                await DisconnectAsync($"{live.Options.PortName} 已移除。请重新插入设备并连接。");
        }
        catch (Exception ex) { Notify("无法刷新串口列表。" + ex.Message); }
        finally { _refreshing = false; }
    }

    private void PortSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_ready) UpdateConnection();
    }

    private async void Configure(object sender, RoutedEventArgs args)
    {
        var dialog = new PortDialog(_options, ActiveRoot);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _options = dialog.Result;
            Summary.Text = _options.Summary;
        }
    }

    private void UseLoopback(object sender, RoutedEventArgs args)
    {
        if (_busy || _session != null) return;
        Ports.SelectedItem = PortOptions.Local;
        if (SelectedPort == PortOptions.Local) ToggleConnection(sender, args);
    }

    private async void ToggleConnection(object sender, RoutedEventArgs args)
    {
        if (_busy || _exiting || _closed) return;
        if (_session != null) { await DisconnectAsync(); return; }
        if (SelectedPort is not string name) return;
        if (_windows.Owner(name) is { } owner)
        {
            ConnectButton.Focus(FocusState.Programmatic);
            ShowSession(owner);
            return;
        }
        int speed = 115200;
        if (name != PortOptions.Local && (!int.TryParse(Baud.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out speed) || speed < 1))
        {
            Notify("请输入有效的正整数波特率。");
            return;
        }
        if (_windows.Members.Any(window => window._lyLink?.UsesSharedPins(name) == true))
        {
            Notify("该串口引脚正由 LY-Link 使用，请先结束当前操作并恢复引脚。");
            return;
        }
        if (!_windows.TryReserve(this, name)) return;
        _busy = true;
        Notice.IsOpen = false;
        UpdateSessionLabels();
        try
        {
            var options = _options with { PortName = name, BaudRate = speed };
            var session = await SerialSession.ConnectAsync(options, _vm.Log);
            if (_closed || _exiting) { await session.DisposeAsync(); return; }
            _session = session;
            if (BusSource.SelectedIndex is 1 or 2) { ResetBusData(); RenderBus(); }
            _options = options with { BaudRate = _options.BaudRate };
            SavePreferences();
            _elapsed.Restart();
            if (_vm.Paused) TogglePause(this, args);
            Draft.Focus(FocusState.Programmatic);
        }
        catch (UnauthorizedAccessException) { Notify($"无法打开 {name}，端口可能被其他程序占用或当前用户没有访问权限。"); }
        catch (Exception ex) { Notify($"无法打开 {name}。{ex.Message}"); }
        finally
        {
            if (_session == null) _windows.Release(this);
            _busy = false;
            UpdateSessionLabels();
            FinishPendingClose();
        }
    }

    private async Task DisconnectAsync(string? reason = null)
    {
        if (_busy || _session is not { } old) return;
        _busy = true;
        _job?.Cancel();
        if (_busSerial) await StopBus();
        if (_slaveSerial) await StopSlave();
        _elapsed.Stop();
        UpdateConnection();
        await StopAnswer();
        await old.DisposeAsync();
        await StopCapture();
        _session = null;
        if (BusSource.SelectedIndex is 1 or 2)
        {
            foreach (var g in _groups) g.State = "串口已断开。这里保留断开前的数据。";
            RenderBus();
        }
        _windows.Release(this);
        _busy = false;
        if (_closed) return;
        if (reason != null || old.Failure != null)
            Notify($"{DateTime.Now:HH:mm:ss}  " + (reason ?? $"连接已断开。{old.Failure!.Message}"));
        UpdateSessionLabels();
        FinishPendingClose();
        Tick();
    }

    private void UpdateConnection()
    {
        bool online = _session != null;
        bool local = SelectedPort == PortOptions.Local;
        var owner = _windows.Owner(SelectedPort);
        bool taken = !online && owner != null && owner != this;
        Ports.IsEnabled = Refresh.IsEnabled = !_busy && !online;
        Baud.IsEnabled = Parameters.IsEnabled = !_busy && !online && !local;
        ConnectButton.IsEnabled = !_busy && (online || Ports.SelectedItem != null);
        SetConnectionStyle(ConnectButton, online);
        ConnectLabel.Text = online ? "断开" : taken ? "切换" : "连接";
        ConnectGlyph.Glyph = online ? "\uE711" : taken ? "\uE8A7" : "\uE71B";
        ToolTipService.SetToolTip(ConnectButton, taken ? $"已由 {owner!.SessionTitle} 占用，切换到该窗口" : null);
        StateLabel.Text = _busy ? (online ? "断开中…" : "连接中…") : online ? "已连接" : "未连接";
        StateDot.Fill = new SolidColorBrush(online ? Windows.UI.Color.FromArgb(255, 20, 160, 91) : Colors.Gray);
        SessionInfo.Text = _session is { } session
            ? session.Options.IsLocal ? "本地回环 · 未使用硬件" : $"{session.Options.PortName}  ·  {session.Options.BaudRate}  ·  {session.Options.Summary}"
            : "";
        SerialArt.Template = (ControlTemplate)Application.Current.Resources[online ? "FlowArt" : "PortArt"];
        EmptyTitle.Text = online ? "等待收发数据" : taken ? $"{SelectedPort} 已占用" : "等待连接";
        EmptyHint.Text = online ? local ? "输入数据并发送，回环会原样返回。" : "已连接到 " + _session!.Options.PortName
            : taken ? $"点击「切换」前往 {owner!.SessionTitle}，或选择其他串口。"
            : "选择串口和波特率，然后点击连接。";
        TryLoopback.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
        TryLoopback.IsEnabled = !_busy && _knownPorts != null;
        // The disabled selector cannot receive pointer events while connected.
        string portLabel = Ports.SelectedItem as string ?? "选择串口";
        ToolTipService.SetToolTip(PortHost, portLabel);
        AutomationProperties.SetHelpText(Ports, portLabel);
        UpdateSessionTitle();
        UpdateSend();
        RenderLines();
    }

    private LineState? _previousLines;
    private void RenderLines()
    {
        var lines = _session?.Lines;
        _previousLines = lines;
        Dtr.IsEnabled = !_busy && !_changingLine && lines != null;
        Rts.IsEnabled = Dtr.IsEnabled && _session!.Options.ManualRts;
        Dtr.IsChecked = lines?.Dtr == true;
        Rts.IsChecked = lines?.Rts == true;
        ToolTipService.SetToolTip(Rts, _session?.Options.ManualRts == false ? "硬件流控已接管 RTS" : "切换 RTS");
        static string Bit(bool? state) => state switch { true => "1", false => "0", _ => "—" };
        Cts.Text = "CTS " + Bit(lines?.Cts);
        Dsr.Text = "DSR " + Bit(lines?.Dsr);
    }

    private async void ChangeLine(object sender, RoutedEventArgs args)
    {
        if (_session == null || _changingLine) return;
        bool dtr = ReferenceEquals(sender, Dtr), enabled = (dtr ? Dtr : Rts).IsChecked == true;
        _changingLine = true;
        Dtr.IsEnabled = Rts.IsEnabled = false;
        try { await _session.ChangeLineAsync(dtr, enabled); }
        catch (Exception ex) { Notify("无法设置控制线。" + ex.Message); }
        finally { _changingLine = false; if (!_closed) RenderLines(); }
    }

    private async void Tick()
    {
        if (_closed || _exiting) return;
        if (_sessionRows.Count > 0 && Environment.TickCount64 >= _refreshSessionsAt) RefreshSessionRows();
        if (!_busy && _session is { Completion.IsCompleted: true }) { await DisconnectAsync(); return; }
        if (!_busy) CheckAutomation();
        SlaveTick();
        WireTick();
        NetworkTick();
        BluetoothTick();
        JointTick();
        if (_session?.Lines != _previousLines && !_changingLine) RenderLines();
        FlushTerminal();
        CheckLogPosition();
        var elapsed = _elapsed.Elapsed;
        string time = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        if (Duration.Text != time) Duration.Text = time;
        if (_vm.Log.State != _lastState) RenderStatus();
    }

    private void RenderStatus()
    {
        var state = _vm.Log.State;
        _lastState = state;
        RecordCount.Text = _vm.Describe(state, HoldingSelection);
        UpdateFollowState();
        Empty.Visibility = _vm.HasRecords ? Visibility.Collapsed : Visibility.Visible;
        FilteredEmpty.Visibility = _vm.HasRecords && _vm.Length == 0 && LogDirection.SelectedIndex > 0
            ? Visibility.Visible : Visibility.Collapsed;
        RxTotal.Text = $"{state.Rx:N0} B";
        TxTotal.Text = $"{state.Tx:N0} B";
        Save.IsEnabled = !_saving && state.Count > 0;
        Copy.IsEnabled = _vm.Length > 0;
        SaveScreen.IsEnabled = _vm.Length > 0;
        Clear.IsEnabled = state.Count > 0;
    }

    private void TimestampChanged(object sender, RoutedEventArgs args) => Reformat();
    private void ViewChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) { if (_ready) Reformat(); }

    private void EncodingChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready) return;
        if (ReferenceEquals(sender, ReceiveCharset))
        {
            Reformat();
            if (!IsDemo) _sampler = null;
        }
        else ValidateDraft();
    }

    private void SyncLayoutButtons()
    {
        CompactLayout.IsChecked = _style.Layout == LogLayout.Compact;
        GroupedLayout.IsChecked = _style.Layout == LogLayout.Grouped;
    }

    private void Reformat()
    {
        bool hex = ViewFormat.SelectedItem == ViewHex;
        ReceiveCharset.IsEnabled = !hex;
        Direction? filter = LogDirection.SelectedIndex switch { 1 => Direction.RX, 2 => Direction.TX, _ => null };
        Timestamp.IsEnabled = CompactLayout.IsEnabled = GroupedLayout.IsEnabled = _style.Labels;
        SyncLayoutButtons();
        bool switching = _vm.Style.Layout != _style.Layout;
        bool hasHit = switching && SearchBar.Visibility == Visibility.Visible && _hit >= 0 && _hit < _hits.Count;
        bool keepPlace = switching && _vm.ScreenLength > 0 && TerminalLayout.Visibility == Visibility.Visible &&
            (_reviewing || !Following) && (_vm.HasNewerRows || _logScroll is { } scroll && scroll.ScrollableHeight - scroll.VerticalOffset > 2);
        // The RichEdit client is the scrollable content, not the ScrollViewer viewport.
        var anchor = hasHit ? _vm.AnchorAt(_hits[_hit]) : keepPlace ? _vm.AnchorAt(_vm.ScreenOffset + Records.Document.GetRangeFromPoint(
            new(2, (_logScroll?.VerticalOffset ?? 0) + 2), PointOptions.ClientCoordinates).StartPosition) : default;
        var reformatted = _vm.Reformat(hex ? WireFormat.Hex : WireFormat.Text, Timestamp.IsChecked == true, RxEncoding, _style, filter);
        if (switching && _vm.Length > 0)
        {
            int position = keepPlace || hasHit ? _vm.PositionOf(anchor) : _vm.Length;
            RenderLog(_vm.WindowAround(position, hasHit ? Query.Text.Length : 0), true, updateSearch: false);
            if (SearchBar.Visibility == Visibility.Visible) Search(preferredHit: _hit);
            if (!HoldingSelection && keepPlace && Following) ReviewHistory();
            if (!HoldingSelection && !Following)
                RestoreLogPosition(position, keepPlace ? PointOptions.Start : PointOptions.None);
        }
        else RenderLog(_vm.Project(reformatted, Following && SearchBar.Visibility != Visibility.Visible, reset: true), true);
        ScrollToLatest();
        if (_ready) RenderStatus();
    }

    private void TogglePause(object sender, RoutedEventArgs args)
    {
        _vm.Paused = !_vm.Paused;
        if (Following) ShowLatestWindow();
        AutomationProperties.SetName(Pause, _vm.Paused ? "继续显示" : "暂停显示");
        ToolTipService.SetToolTip(Pause, _vm.Paused ? "继续显示" : "暂停显示，继续接收和计数");
        PauseGlyph.Glyph = _vm.Paused ? "\uE768" : "\uE769";
        Tick();
        RenderStatus();
    }

    private void ClearLog(object sender, RoutedEventArgs args)
    {
        _vm.Clear();
        _reviewing = false;
        _unseen = 0;
        Reformat();
        if (!IsDemo) _sampler = null;
    }
    private void Reset(object sender, RoutedEventArgs args) { _vm.Log.ResetCounters(); RenderStatus(); }

    private void CopyLog(object sender, RoutedEventArgs args) => CopyLogText(allowAll: true);

    private void CopyLogText(bool allowAll)
    {
        try
        {
            var data = new DataPackage();
            var selection = Records.Document.Selection;
            // ITextSelection.Length is signed when dragging backwards. Ctrl+C never falls back to the entire log.
            var text = selection.Length != 0 ? selection.Text : allowAll ? _vm.Text : "";
            if (string.IsNullOrEmpty(text)) return;
            data.SetText(TerminalText.ClipboardText(text));
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception ex) { Notify("复制失败。" + ex.Message); }
    }

    private async void SaveText(object sender, RoutedEventArgs args) => await ExportAsync(false);
    private async void SaveBinary(object sender, RoutedEventArgs args) => await ExportAsync(true);

    private async void SaveVisibleText(object sender, RoutedEventArgs args)
    {
        if (_saving || _vm.Length == 0) return;
        _saving = true;
        Save.IsEnabled = false;
        try
        {
            string text = TerminalText.ClipboardText(_vm.Text);
            string? path = await PickSave(LogFileName("view"), ".txt", "当前显示文本");
            if (path == null || _closed) return;
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(true));
            Notify($"已保存当前显示文本到 {Path.GetFileName(path)}。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("保存失败。" + ex.Message); }
        finally { _saving = false; if (!_closed) RenderStatus(); }
    }

    private async Task ExportAsync(bool binary)
    {
        if (_saving) return;
        _saving = true;
        Save.IsEnabled = false;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = LogFileName("log") };
            picker.FileTypeChoices.Add(binary ? "原始 RX 字节" : "收发日志", new[] { binary ? ".bin" : ".txt" });
            InitializeWithWindow.Initialize(picker, ActiveHandle);
            var file = await picker.PickSaveFileAsync();
            if (file == null || _closed) return;
            var snapshot = _vm.Log.Read();
            var format = _vm.Format;
            var charset = _vm.Encoding;
            await Task.Run(async () =>
            {
                await using var stream = new FileStream(file.Path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, true);
                await TrafficLog.ExportAsync(stream, snapshot.Entries, format, binary, charset);
            });
            Notify($"已保存 {file.Name}" + (snapshot.State.Evicted > 0 ? "，仅包含当前缓冲区中的记录。" : "。"), InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("保存失败。" + ex.Message); }
        finally { _saving = false; if (!_closed) RenderStatus(); }
    }

    private void SendModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready) return;
        _drafts[_draftMode] = Draft.Text;
        _endings[_draftMode] = Ending.SelectedIndex;
        _draftMode = SendFormat.SelectedIndex;
        SendCharset.IsEnabled = _draftMode == 0;
        Draft.PlaceholderText = _draftMode == 0 ? "输入文本" : "输入十六进制字节，例如 01 03 00 00 00 02";
        Draft.Text = _drafts[_draftMode];
        Ending.SelectedIndex = _endings[_draftMode];
        ValidateDraft();
    }

    private void DraftChanged(object sender, TextChangedEventArgs args) { if (_ready) ValidateDraft(); }
    private void EndingChanged(object sender, SelectionChangedEventArgs args) { if (_ready) ValidateDraft(); }
    private void ClearDraft(object sender, RoutedEventArgs args) => Draft.Text = "";

    private void ValidateDraft()
    {
        var command = CurrentCommand();
        _inputLines = TerminalText.InputLines(command.Payload);
        _packet = command.Build();
        var prefix = _packet.Suffix.Length == 0 ? "" : $"附加 {_packet.Suffix}   ·   ";
        var flags = (Escapes.IsChecked == true && _draftMode == 0 ? "转义 · " : "") +
            (CheckMode.SelectedIndex > 0 ? ((ComboBoxItem)CheckMode.SelectedItem).Content + " · " : "");
        string size = $"{_packet.Bytes.Length:N0} B";
        Preview.Text = _job != null ? _progress : _packet.Error ?? size;
        string details = _job != null || _packet.Error != null ? Preview.Text : $"{flags}{prefix}{size}";
        ToolTipService.SetToolTip(Preview, details);
        AutomationProperties.SetHelpText(Preview, details);
        if (_packet.Error != null) Preview.Foreground = new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark ? Colors.Salmon : Colors.Firebrick);
        else Preview.ClearValue(TextBlock.ForegroundProperty);
        UpdateSend();
    }



    private async void DraftKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter ||
            !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)) return;
        args.Handled = true;
        await SendPacketAsync();
    }

    private async void SendClick(object sender, RoutedEventArgs args) => await SendPacketAsync();

}
