using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using FluentUartAssist.Core;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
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
    private readonly Preferences _saved = Preferences.Load(LocalFiles.PathFor("settings.json"));
    private string? SelectedPort => Ports.SelectedItem is string label
        ? _names.FirstOrDefault(pair => pair.Value == label).Key : null;
    private Charset TxEncoding => (Charset)SendCharset.SelectedIndex;
    private Charset RxEncoding => (Charset)ReceiveCharset.SelectedIndex;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDrag);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.ico"));
        VersionLabel.Text = "v" + Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        _style = _saved.Terminal;
        ApplyFont();
        Records.Document.UndoLimit = 0;
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(TerminalShortcuts), true);
        _options = _saved.Port;
        Summary.Text = _options.Summary;
        string savedBaud = _options.BaudRate.ToString(CultureInfo.InvariantCulture);
        string[] baudRates = ["1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600", "1000000", "2000000"];
        if (!baudRates.Contains(savedBaud)) baudRates = [.. baudRates, savedBaud];
        Baud.ItemsSource = baudRates;
        Baud.SelectedIndex = Array.IndexOf(baudRates, savedBaud);
        ReceiveCharset.SelectedIndex = (int)_saved.Receive;
        SendCharset.SelectedIndex = (int)_saved.Send;
        Ending.SelectedIndex = (int)_saved.TextEnding;
        Timestamp.IsChecked = _saved.Timestamp;
        Root.RequestedTheme = (ElementTheme)_saved.Theme;
        ViewFormat.SelectedItem = _saved.HexView ? ViewHex : ViewText;
        Reformat();
        _display.Tick += (_, _) => Tick();
        _devices.Tick += RefreshPorts;
        _plotTimer.Tick += (_, _) => RefreshPlot();
        AppWindow.Closing += ClosingWindow;
        Closed += OnClosed;
        _ready = true;
        ApplyTheme();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        double scale = Root.XamlRoot.RasterizationScale;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min((int)(1180 * scale), area.Width - 32);
        int height = Math.Min((int)(840 * scale), area.Height - 32);
        AppWindow.MoveAndResize(new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        SetMinimumSize();
        Root.XamlRoot.Changed += (_, _) => SetMinimumSize();
        Root.SizeChanged += (_, _) => ConnectedState.Visibility = Root.ActualWidth < 910 ? Visibility.Collapsed : Visibility.Visible;
        // A user scrolling up can review older data without being pulled to the bottom.
        Records.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(Records).Properties.MouseWheelDelta > 0) Follow.IsChecked = false;
        }), true);
        Records.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _scrolling = true), true);
        Records.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => _scrolling = false), true);
        Records.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => _scrolling = false), true);
        Records.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => _scrolling = false), true);
        _logScroll = FindScroll(Records);
        if (_logScroll is { } scroll)
            scroll.ViewChanging += (_, e) =>
            {
                if (_scrolling && e.NextView.VerticalOffset < scroll.VerticalOffset - 2) Follow.IsChecked = false;
            };
        InitializeLibrary();
        RefreshPorts(this, null);
        UpdateConnection();
        ValidateDraft();
        RenderStatus();
        _display.Start();
        _devices.Start();
        InitializeUpdates();
    }

    private void SetMinimumSize()
    {
        if (_closed || Root.XamlRoot is null || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        double scale = Root.XamlRoot.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)(800 * scale);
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
        SavePreferences();
        _closed = true;
        _updateTask?.Cancel();
        _job?.Cancel();
        _display.Stop();
        _devices.Stop();
        _plotTimer.Stop();
        if (_session is { } session) await session.DisposeAsync();
    }

    private void SavePreferences()
    {
        int baud = int.TryParse(Baud.Text, out var speed) && speed > 0 ? speed : _options.BaudRate;
        var prefs = new Preferences
        {
            Port = _options with { PortName = SelectedPort ?? _options.PortName, BaudRate = baud },
            Terminal = _style,
            Receive = RxEncoding, Send = TxEncoding, Timestamp = Timestamp.IsChecked == true,
            Theme = (int)Root.RequestedTheme, HexView = ViewFormat.SelectedItem == ViewHex,
            TextEnding = (LineEnding)(_draftMode == 0 ? Ending.SelectedIndex : _endings[0])
        };
        try { LocalFiles.Save(LocalFiles.PathFor("settings.json"), prefs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { if (!_closed) Notify("参数无法保存。" + ex.Message); }
    }

    private void ThemeChanged(FrameworkElement sender, object args)
    {
        if (_ready) ApplyTheme();
    }

    private void ToggleTheme(object sender, RoutedEventArgs args) =>
        Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;

    private void ApplyTheme()
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        ThemeIcon.Glyph = dark ? "\uE706" : "\uE708";
        var title = AppWindow.TitleBar;
        title.ButtonBackgroundColor = Colors.Transparent;
        title.ButtonInactiveBackgroundColor = Colors.Transparent;
        title.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        title.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24, 128, 128, 128);
        title.ButtonHoverForegroundColor = title.ButtonForegroundColor;
        if (_onPlot) DrawPlot();
        if (_vm.Length > 0) Reformat();
    }

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        if (_closed) return;
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private async void RefreshPorts(object? sender, object? args)
    {
        if (_refreshing || _closed) return;
        _refreshing = true;
        try
        {
            var names = await Task.Run(PortOptions.Available);
            if (_closed) return;
            if (_knownPorts == null || !names.SequenceEqual(_knownPorts) || ReferenceEquals(sender, Refresh))
            {
                var details = await Task.Run(() => PortNames.Read(names));
                if (_closed) return;
                string? previous = SelectedPort ?? _options.PortName;
                _knownPorts = names;
                _names = details;
                Ports.ItemsSource = details.Values.ToArray();
                Ports.SelectedItem = details.GetValueOrDefault(previous)
                    ?? (previous.Length == 0 && names.Length == 1 ? details[names[0]] : null);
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
        var dialog = new PortDialog(_options, Root);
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
        ToggleConnection(sender, args);
    }

    private async void ToggleConnection(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        if (_session != null) { await DisconnectAsync(); return; }
        if (SelectedPort is not string name) return;
        int speed = 115200;
        if (name != PortOptions.Local && (!int.TryParse(Baud.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out speed) || speed < 1))
        {
            Notify("请输入有效的正整数波特率。");
            return;
        }
        _busy = true;
        Notice.IsOpen = false;
        UpdateConnection();
        try
        {
            var options = _options with { PortName = name, BaudRate = speed };
            var session = await SerialSession.ConnectAsync(options, _vm.Log);
            if (_closed) { await session.DisposeAsync(); return; }
            _session = session;
            _options = options with { BaudRate = _options.BaudRate };
            SavePreferences();
            _elapsed.Restart();
            if (_vm.Paused) TogglePause(this, args);
            Draft.Focus(FocusState.Programmatic);
        }
        catch (UnauthorizedAccessException) { Notify($"无法打开 {name}，端口可能被其他程序占用或当前用户没有访问权限。"); }
        catch (Exception ex) { Notify($"无法打开 {name}。{ex.Message}"); }
        finally { _busy = false; if (!_closed) UpdateConnection(); }
    }

    private async Task DisconnectAsync(string? reason = null)
    {
        if (_busy || _session is not { } old) return;
        _busy = true;
        _job?.Cancel();
        _elapsed.Stop();
        UpdateConnection();
        await StopAnswer();
        await old.DisposeAsync();
        await StopCapture();
        _session = null;
        _busy = false;
        if (_closed) return;
        if (reason != null || old.Failure != null)
            Notify($"{DateTime.Now:HH:mm:ss}  " + (reason ?? $"连接已断开。{old.Failure!.Message}"));
        UpdateConnection();
        Tick();
    }

    private void UpdateConnection()
    {
        bool online = _session != null;
        bool local = SelectedPort == PortOptions.Local;
        Ports.IsEnabled = Refresh.IsEnabled = !_busy && !online;
        Baud.IsEnabled = Parameters.IsEnabled = !_busy && !online && !local;
        ConnectButton.IsEnabled = !_busy && (online || Ports.SelectedItem != null);
        ConnectButton.Style = (Style)Application.Current.Resources[online ? "DefaultButtonStyle" : "AccentButtonStyle"];
        ConnectLabel.Text = online ? "断开" : "连接";
        ConnectGlyph.Glyph = online ? "\uE711" : "\uE71B";
        StateLabel.Text = _busy ? (online ? "断开中…" : "连接中…") : online ? "已连接" : "未连接";
        StateDot.Fill = new SolidColorBrush(online ? Windows.UI.Color.FromArgb(255, 20, 160, 91) : Colors.Gray);
        SessionInfo.Text = _session is { } session
            ? session.Options.IsLocal ? "本地回环 · 未使用硬件" : $"{session.Options.PortName}  ·  {session.Options.BaudRate}  ·  {session.Options.Summary}"
            : "";
        EmptyTitle.Text = online ? "等待收发数据" : "等待连接";
        EmptyHint.Text = online ? local ? "输入数据并发送，回环会原样返回。" : "已连接到 " + _session!.Options.PortName
            : "选择串口和波特率，然后点击连接。";
        TryLoopback.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
        TryLoopback.IsEnabled = !_busy && _knownPorts != null;
        ToolTipService.SetToolTip(Ports, Ports.SelectedItem as string ?? "选择串口");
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
        if (_closed) return;
        if (!_busy && _session is { Completion.IsCompleted: true }) { await DisconnectAsync(); return; }
        if (!_busy) CheckAutomation();
        if (_session?.Lines != _previousLines && !_changingLine) RenderLines();
        if (!_scrolling && !HoldingSelection && _vm.Refresh() is { } change)
        {
            RenderLog(change);
            ScrollToLatest();
            RenderStatus();
        }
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

    private void ScrollToLatest()
    {
        if (_scrollPending || _vm.Length == 0 || Follow.IsChecked != true || HoldingSelection) return;
        // Wait for the new paragraphs to be measured, combining pending scrolls within a UI frame.
        _scrollPending = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _scrollPending = false;
            if (_closed || _vm.Length == 0 || _scrolling || HoldingSelection ||
                Follow.IsChecked != true || TerminalLayout.Visibility != Visibility.Visible) return;
            if (_logScroll is { } scroll) scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            else Records.Document.GetRange(_vm.Length, _vm.Length).ScrollIntoView(Microsoft.UI.Text.PointOptions.None);
        });
    }

    private void FollowChanged(object sender, RoutedEventArgs args) => ScrollToLatest();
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

    private void Reformat()
    {
        bool hex = ViewFormat.SelectedItem == ViewHex;
        ReceiveCharset.IsEnabled = !hex;
        Direction? filter = LogDirection.SelectedIndex switch { 1 => Direction.RX, 2 => Direction.TX, _ => null };
        Timestamp.IsEnabled = _style.Labels;
        RenderLog(_vm.Reformat(hex ? WireFormat.Hex : WireFormat.Text, Timestamp.IsChecked == true, RxEncoding, _style, filter), true);
        ScrollToLatest();
        if (_ready) RenderStatus();
    }

    private void TogglePause(object sender, RoutedEventArgs args)
    {
        _vm.Paused = !_vm.Paused;
        PauseLabel.Text = _vm.Paused ? "继续" : "暂停";
        PauseGlyph.Glyph = _vm.Paused ? "\uE768" : "\uE769";
        Tick();
        RenderStatus();
    }

    private void ClearLog(object sender, RoutedEventArgs args)
    {
        _vm.Clear();
        Reformat();
        if (!IsDemo) _sampler = null;
    }
    private void Reset(object sender, RoutedEventArgs args) { _vm.Log.ResetCounters(); RenderStatus(); }

    private void CopyLog(object sender, RoutedEventArgs args)
    {
        try
        {
            var data = new DataPackage();
            var selection = Records.Document.Selection;
            var text = selection.Length > 0 ? selection.Text : _vm.Text;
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
            string? path = await PickSave($"UART-view-{DateTime.Now:yyyyMMdd-HHmmss}", ".txt", "当前显示文本");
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
            var picker = new FileSavePicker { SuggestedFileName = $"UART-{DateTime.Now:yyyyMMdd-HHmmss}" };
            picker.FileTypeChoices.Add(binary ? "原始 RX 字节" : "收发日志", new[] { binary ? ".bin" : ".txt" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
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
        _packet = CurrentCommand().Build();
        var prefix = _packet.Suffix.Length == 0 ? "" : $"附加 {_packet.Suffix}   ·   ";
        var flags = (Escapes.IsChecked == true && _draftMode == 0 ? "转义 · " : "") +
            (CheckMode.SelectedIndex > 0 ? ((ComboBoxItem)CheckMode.SelectedItem).Content + " · " : "");
        Preview.Text = _job != null ? _progress : _packet.Error ?? $"{flags}{prefix}{_packet.Bytes.Length:N0} B";
        ToolTipService.SetToolTip(Preview, Preview.Text);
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
