using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using RailPath = Microsoft.UI.Xaml.Shapes.Path;
using Windows.Graphics;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed record ToolTarget(string Title, FrameworkElement Page, Action Show, ToolPane? Pane = null);
    private sealed record Floating(ToolTarget Target, NetworkWindow Window, Panel Parent, int Index);
    private readonly Dictionary<FrameworkElement, Floating> _floating = [];
    private readonly Dictionary<FrameworkElement, ToolTarget> _targets = [];
    private readonly Dictionary<ToggleButton, TextBlock> _labels = [];
    private bool _iconOnly, _expanded;
    private NetworkWindow? _activeTool;
    private FrameworkElement ActiveRoot => _activeTool?.Surface ?? Root;
    private nint ActiveHandle => WindowNative.GetWindowHandle((Window?)_activeTool ?? this);
    private bool InMain(FrameworkElement page) => page.Visibility == Visibility.Visible && !_floating.ContainsKey(page);
    private double LayoutWidth => Root.ActualWidth - (_expanded ? 96 : 0);

    private void InitializeToolWindows()
    {
        Activated += (_, args) => { if (args.WindowActivationState != WindowActivationState.Deactivated) _activeTool = null; };
        void Add(ToggleButton nav, string title, FrameworkElement page, RoutedEventHandler open)
        {
            var target = new ToolTarget(title, page, () => open(this, new()));
            _targets.Add(page, target);
            LabelRail(nav, target);
        }
        Add(NavTerminal, "串口终端", SerialWorkspace, OpenSerial);
        _targets.Add(PlotLayout, new("数据曲线", PlotLayout, () => OpenPlot(this, new())));
        WatchHandle(NavPlot, _targets[PlotLayout]);
        Add(NavNetwork, "网络调试", NetLayout, OpenNetwork);
        Add(NavBluetooth, "蓝牙调试", BluetoothLayout, OpenBluetooth);
        Add(NavBus, "Modbus", BusLayout, OpenBus);
        Add(NavWire, "协议解析", WireLayout, OpenWire);
        Add(NavDataFiles, "数据文件", DataLayout, OpenDataFiles);
        WatchHandle(DataHeading, _targets[DataLayout]);
        Add(NavJoint, "联合调试", JointLayout, OpenJoint);
        WatchHandle(JointTitle, _targets[JointLayout]);
        Add(NavLogic, "逻辑分析仪", LogicLayout, OpenLogic);
        Add(NavPower, "电源分析仪", PowerLayout, OpenPower);
        Add(NavFlash, "固件烧录", FlashLayout, OpenFlash);
        Add(NavLyLink, "LY-Link 管理", LyLinkLayout, OpenLyLink);
        Add(NavGerber, "硬件图纸", GerberLayout, OpenGerber);
        WatchHandle(GerberTitle, _targets[GerberLayout]);
        Add(NavSettings, "设置", SettingsLayout, OpenSettings);
        Add(NavUpdate, "关于和更新", UpdateLayout, OpenUpdates);
        WatchHandle(NetworkGrip, _targets[NetLayout]);
        foreach (var (handle, page) in new[] { (LogicHeading, LogicLayout), (PowerHeading, PowerLayout), (FlashTitle, FlashLayout) })
            WatchHandle(handle, _targets[page]);
        WatchHandle(Heading, null);
        WatchHandle(ToolHeader, null);
        SizeRail();
    }

    private void LabelRail(ToggleButton button, ToolTarget target)
    {
        var icon = (RailPath)button.Content;
        button.Content = null;
        var caption = new TextBlock { Text = target.Title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        // Shape.Stroke does not inherit the ToggleButton's checked foreground.
        void UpdateGlyph(object sender, RoutedEventArgs args) =>
            icon.Style = (Style)RailHost.Resources[button.IsChecked == true ? "SelectedRailGlyph" : "RailGlyph"];
        button.Checked += UpdateGlyph;
        button.Unchecked += UpdateGlyph;
        if (button.IsChecked == true) UpdateGlyph(button, new());
        var line = new Grid { ColumnDefinitions = { new() { Width = new GridLength(40) }, new() { Width = GridLength.Auto } } };
        Grid.SetColumn(caption, 1);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(icon);
        line.Children.Add(caption);
        button.Content = line;
        _labels[button] = caption;
        ToolTipService.SetToolTip(button, target.Title + " · 拖动或右键独立显示");
        WatchHandle(button, target);
    }

    private void ToggleRail(object sender, RoutedEventArgs args)
    {
        _iconOnly = _expanded;
        SizeRail();
        ResizeDock();
        UpdateHeader();
        SavePreferences();
    }

    private void SizeRail()
    {
        _expanded = !_iconOnly && Root.ActualWidth >= 770;
        double width = _expanded ? 148 : 52;
        RailHost.Width = _editingRail ? 148 : width;
        RailHeader.Orientation = _expanded || _editingRail ? Orientation.Horizontal : Orientation.Vertical;
        bool shortRail = !_editingRail && Root.ActualHeight < (_expanded ? 680 : 730);
        RailPages.Spacing = shortRail ? 2 : 4;
        RailHeader.Spacing = shortRail ? 0 : _expanded || _editingRail ? 8 : 2;
        RailSwitch.Height = FindToolButton.Height = SortPages.Height = shortRail ? 32 : 36;
        RailMenuDivider.Visibility = ShowFlash(!_expanded && !_editingRail);
        PageDivider.Visibility = ShowFlash(!shortRail);
        Workspace.Margin = new Thickness(width, 0, 10, 0);
        string hint = _expanded ? "收起导航文字" : "展开导航文字";
        RailSwitch.Visibility = ShowFlash(!_editingRail && Root.ActualWidth >= 770);
        ToolTipService.SetToolTip(RailSwitch, hint);
        AutomationProperties.SetName(RailSwitch, hint);
        foreach (var dot in new[] { SerialDot, BluetoothDot, NetworkDot, BusDot, JointDot, LyLinkDot })
        {
            dot.Width = dot.Height = _expanded ? 8 : 6;
            dot.Margin = new Thickness(0, 0, _expanded ? 12 : 3, 0);
        }
        foreach (var (nav, label) in _labels)
        {
            nav.Width = width - 12;
            nav.Height = shortRail ? 32 : 36;
            label.Visibility = ShowFlash(_expanded);
        }
    }

    private ToolTarget? MainPage => _targets.Values.FirstOrDefault(t => t.Pane == null && t.Page != PlotLayout && InMain(t.Page));

    private ToolTarget DefinePane(ToolPane pane)
    {
        Grid page = pane switch
        {
            ToolPane.Library => LibraryPage,
            ToolPane.History => HistoryPage,
            ToolPane.Check => ChecksumPage,
            ToolPane.Ascii => AsciiPage,
            ToolPane.Modbus => ModbusPage,
            _ => Editor(pane).Page
        };
        if (_targets.TryGetValue(page, out var target)) return target;
        return _targets[page] = new(Tools[(int)pane].Title, page, () => ShowTool(pane), pane);
    }

    private bool FocusFloating(FrameworkElement page)
    {
        if (!_floating.TryGetValue(page, out var tool)) return false;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && !_exiting && _floating.ContainsKey(page)) RestoreWindow(tool.Window);
        });
        return true;
    }

    private void FloatDock(object sender, RoutedEventArgs args) => FloatTool(DefinePane(_tool), null);
    private void BringTerminalBack(object sender, RoutedEventArgs args) => ReturnTool(SerialWorkspace);

    private void FloatTool(ToolTarget target, PointInt32? drop)
    {
        if (_closed || _exiting) return;
        var page = target.Page;
        if (page == NetLayout)
        {
            if (_networkWindow == null) DetachNetwork(drop);
            else RestoreWindow(_networkWindow);
            return;
        }
        if (FocusFloating(page) || page.Parent is not Panel parent) return;
        var prior = MainPage;
        int index = parent.Children.IndexOf(page);
        bool wasVisible = page.Visibility == Visibility.Visible;
        NetworkWindow? window = null;
        try
        {
            if (target.Pane == null && page != PlotLayout && !wasVisible) target.Show();
            if (page == HistoryPage) RenderCommands(true);
            var area = (drop is { } pt ? DisplayArea.GetFromPoint(pt, DisplayAreaFallback.Nearest) :
                DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)).WorkArea;
            double scale = Root.XamlRoot.RasterizationScale;
            int w = Math.Min(area.Width, (int)((target.Pane != null ? 480 : 1024) * scale));
            int h = Math.Min(area.Height, (int)(760 * scale));
            int x = Math.Clamp(drop?.X - 50 ?? area.X + (area.Width - w) / 2, area.X, area.X + area.Width - w);
            int y = Math.Clamp(drop?.Y - 20 ?? area.Y + (area.Height - h) / 2, area.Y, area.Y + area.Height - h);
            window = new NetworkWindow { Title = target.Title + "  ·  " + Title };
            window.Configure(target.Title, target.Pane != null, page == SerialWorkspace);
            ApplyFloatingTheme(window);
            window.AppWindow.MoveAndResize(new(x, y, w, h));
            window.DockRequested += () => ReturnTool(page);
            window.ArrangeRequested += () => ArrangeTool(page);
            window.AppWindow.Closing += ToolClosing;
            window.Closed += (_, args) =>
            {
                if (_closed || _exiting || !_floating.ContainsKey(page)) return;
                args.Handled = true;
                ReturnTool(page);
            };
            window.Activated += (_, a) =>
            {
                if (a.WindowActivationState != WindowActivationState.Deactivated && _floating.ContainsKey(page))
                    _activeTool = window;
            };
            window.Surface.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(TerminalShortcuts), true);
            _floating.Add(page, new(target, window, parent, index));
            EndReorder(false);
            _fileDrops.GetValueOrDefault(page)?.Detach();
            parent.Children.Remove(page);
            window.Host.Children.Add(page);
            page.Visibility = Visibility.Visible;
            if (page == BusLayout)
            {
                WorkspaceHeader.Children.Remove(TcpBar);
                window.Extra.Children.Add(TcpBar);
            }
            if (page == SerialWorkspace)
            {
                WorkspaceHeader.Children.Remove(SerialBar);
                window.Extra.Children.Add(SerialBar);
            }
            if (page == DataLayout) SizeDataLayout();
            if (page == JointLayout) SizeJoint();
            if (page == PlotLayout) SetSerialView(false);
            else if (target.Pane is ToolPane pane)
            {
                if (pane == _tool) CloseDock(this, new());
                if (pane is ToolPane.Batch or ToolPane.Answer) Editor(pane).BuildPlan();
            }
            else if (prior != null && prior.Page != page) prior.Show();
            else ShowFallback();
            SyncRail();
            window.Activate();
        }
        catch (Exception ex)
        {
            if (_floating.TryGetValue(page, out var entry)) RestoreTool(entry);
            else window?.Close();
            page.Visibility = ShowFlash(wasVisible);
            prior?.Show();
            Notify("无法独立显示" + target.Title + "。" + ex.Message);
        }
    }

    private void ShowFallback()
    {
        if (!_floating.ContainsKey(SerialWorkspace)) { OpenTerminal(this, new()); return; }
        HideWorkspaces();
        WindowHome.Visibility = Visibility.Visible;
        Heading.Text = "工作台";
        SyncRail();
    }

    private void ApplyFloatingTheme(NetworkWindow window)
    {
        var root = window.Surface;
        ApplyPalette(root.Resources);
        root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        root.RequestedTheme = Root.ActualTheme;
    }

    private void ToolClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_floating.Values.FirstOrDefault(t => t.Window.AppWindow.Id == sender.Id) is not { } tool) return;
        args.Cancel = true;
        ReturnTool(tool.Target.Page);
    }

    private void ReturnTool(FrameworkElement page) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _exiting || !_floating.TryGetValue(page, out var entry)) return;
        if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(entry.Window.Surface.XamlRoot).Count != 0)
        {
            entry.Window.ShowMessage("请先关闭弹出的菜单或对话框。", InfoBarSeverity.Informational);
            return;
        }
        EndReorder(false);
        RestoreTool(entry);
        RestoreWindow(this);
        entry.Target.Show();
        ResizeDock();
        UpdateHeader();
    });

    private void RestoreTool(Floating entry)
    {
        var page = entry.Target.Page;
        var window = entry.Window;
        // Unloaded can arrive after the floating HWND has already been destroyed.
        _fileDrops.GetValueOrDefault(page)?.Detach();
        _floating.Remove(page);
        if (_activeTool == window) _activeTool = null;
        foreach (var bar in new UIElement[] { SerialBar, TcpBar })
        {
            if (bar is not FrameworkElement element || element.Parent != window.Extra) continue;
            window.Extra.Children.Remove(bar);
            WorkspaceHeader.Children.Add(bar);
        }
        if (page.Parent == window.Host) window.Host.Children.Remove(page);
        if (page.Parent == null) entry.Parent.Children.Insert(Math.Min(entry.Index, entry.Parent.Children.Count), page);
        window.AppWindow.Closing -= ToolClosing;
        window.Close();
    }

    private void CloseToolWindows()
    {
        foreach (var item in _floating.Values.ToArray())
        {
            item.Window.AppWindow.Closing -= ToolClosing;
            item.Window.Close();
        }
        _floating.Clear();
        _activeTool = null;
    }

    private void ArrangeTool(FrameworkElement page)
    {
        if (!_floating.TryGetValue(page, out var entry)) return;
        var bounds = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var other = entry.Window;
        double scale = Root.XamlRoot.RasterizationScale;
        int minimum = (int)Math.Ceiling(MinimumWidth * scale);
        int right = (int)Math.Ceiling((entry.Target.Pane != null ? 420 : MinimumWidth) * scale);
        if (bounds.Width < minimum + right)
        {
            other.ShowMessage("当前屏幕宽度不足以并排显示。", InfoBarSeverity.Informational);
            return;
        }
        int split = entry.Target.Pane == null ? bounds.Width / 2 : bounds.Width - right;
        foreach (var item in new Window[] { this, other })
            if (item.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Restored)
                presenter.Restore();
        AppWindow.MoveAndResize(new(bounds.X, bounds.Y, split, bounds.Height));
        other.AppWindow.MoveAndResize(new(bounds.X + split, bounds.Y, bounds.Width - split, bounds.Height));
        other.Activate();
    }
}
