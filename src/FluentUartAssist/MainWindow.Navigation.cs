using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static readonly ToolPane[] DefaultTools =
        [ToolPane.Library, ToolPane.History, ToolPane.Batch, ToolPane.Answer, ToolPane.Check, ToolPane.Ascii];
    private List<ToolPane> _order = [];
    private HashSet<ToolPane> _hidden = [];
    private readonly Dictionary<ToolPane, (ToggleButton Button, Ellipse Dot, TextBlock Label)> _rail = [];
    private int _toolWidth;
    private bool _draggingDock;

    private static List<ToolPane> RestoreToolOrder(string[] order)
    {
        var tools = DefaultTools.OrderBy(t => Array.IndexOf(order, t.ToString()) is int i && i >= 0 ? i : int.MaxValue).ToList();
        // Older layouts had a single shortcut/history pane.
        if (!order.Contains(nameof(ToolPane.History)))
        {
            tools.Remove(ToolPane.History);
            tools.Insert(tools.IndexOf(ToolPane.Library) + 1, ToolPane.History);
        }
        return tools;
    }

    private void LoadLayout(Preferences prefs)
    {
        _iconOnly = prefs.IconOnly;
        _toolWidth = Math.Clamp(prefs.ToolWidth, 380, 720);
        _order = RestoreToolOrder(prefs.ToolOrder?.Split(',') ?? []);
        _hidden = DefaultTools.Where(p => (prefs.HiddenTools?.Split(',') ?? []).Contains(p.ToString())).ToHashSet();
        ThemeChoice.ItemsSource = new[] { "跟随系统", "浅色", "深色" };
        ThemeChoice.SelectionChanged += (_, _) =>
        {
            if (ThemeChoice.SelectedIndex < 0) return;
            Root.RequestedTheme = (ElementTheme)ThemeChoice.SelectedIndex;
        };
        DockGrip.PointerPressed += (_, e) => _draggingDock = DockGrip.CapturePointer(e.Pointer);
        DockGrip.PointerMoved += (_, e) =>
        {
            if (!_draggingDock) return;
            _toolWidth = Math.Clamp((int)(TerminalLayout.ActualWidth - e.GetCurrentPoint(TerminalLayout).Position.X), 380, 720);
            ResizeDock();
        };
        DockGrip.PointerReleased += (_, e) => DockGrip.ReleasePointerCapture(e.Pointer);
        DockGrip.PointerCaptureLost += (_, _) => { _draggingDock = false; if (_ready) SavePreferences(); };
        DockGrip.DoubleTapped += (_, _) => { _toolWidth = 380; ResizeDock(); SavePreferences(); };
    }

    private void UpdateHeader()
    {
        if (InMain(SettingsLayout)) ThemeChoice.SelectedIndex = (int)Root.RequestedTheme;
        CheckedBadge.Visibility = NavUpdate.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        bool terminal = InMain(SerialWorkspace) && !_serialPlot;
        bool focused = terminal && _focusLog;
        WorkspaceHeader.Height = 52;
        bool fullLog = !_serialPlot && _focusLog;
        SerialStrip.Visibility = ShowFlash(!fullLog);
        SerialWorkspace.Margin = new Thickness(0, focused ? 6 : 0, 0, 0);
        FocusIcon.Glyph = fullLog ? "\uE73F" : "\uE740";
        AutomationProperties.SetName(FocusLog, fullLog ? "退出专注模式" : "进入专注模式");
        bool bus = InMain(BusLayout);
        if (bus && SlaveSelected) SlaveLink.Content = LayoutWidth < 730 ? "联调…" : "主站联调…";
        bool network = InMain(NetLayout);
        NetworkGrip.Visibility = FloatNetwork.Visibility = NetCounts.Visibility = network ? Visibility.Visible : Visibility.Collapsed;
        PowerHeading.Visibility = ShowFlash(!_floating.ContainsKey(PowerLayout) && PowerLayout.ActualWidth >= 640);
        SizeLogicToolbar();
        FlashTitle.Visibility = ShowFlash(!_floating.ContainsKey(FlashLayout) && FlashLayout.ActualWidth > 680);
        bool logic = InMain(LogicLayout);
        LogicStatusBar.Visibility = logic ? Visibility.Visible : Visibility.Collapsed;
        bool power = InMain(PowerLayout);
        PowerFooter.Visibility = power ? Visibility.Visible : Visibility.Collapsed;
        bool bluetooth = InMain(BluetoothLayout);
        BluetoothFooter.Visibility = ShowFlash(bluetooth);
        bool lyLink = InMain(LyLinkLayout);
        LyLinkFooter.Visibility = ShowFlash(lyLink);
        bool gerber = InMain(GerberLayout);
        GerberFooter.Visibility = ShowFlash(gerber);
        SerialFooter.Visibility = bus || network || bluetooth || lyLink || logic || power || gerber ? Visibility.Collapsed : Visibility.Visible;
        BusFooter.Visibility = bus ? Visibility.Visible : Visibility.Collapsed;
        TcpBar.Visibility = BusLayout.Visibility == Visibility.Visible && !SlaveSelected && !PointSelected && BusSource.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        bool config = WindowHome.Visibility == Visibility.Visible || network || (bus && PointSelected) || (bus && (SlaveSelected ? SlaveProtocol.SelectedIndex == 0 : BusSource.SelectedIndex is 0 or 3))
            || InMain(SettingsLayout) || InMain(UpdateLayout);
        bool compactBus = bus && config && TcpBar.Visibility == Visibility.Collapsed &&
            (Root.ActualHeight < 730 || LayoutWidth < 760);
        WorkspaceHeader.Visibility = focused || compactBus || bluetooth || lyLink || logic || power || gerber || InMain(FlashLayout) || InMain(JointLayout) || InMain(DataLayout) ? Visibility.Collapsed : Visibility.Visible;
        BusLayout.Margin = new Thickness(0, compactBus ? 6 : 0, 0, 0);
        SerialBar.Visibility = ShowFlash(_floating.ContainsKey(SerialWorkspace) ? !fullLog : !config);
        ConnectedState.Visibility = config || LayoutWidth < 910 ? Visibility.Collapsed : Visibility.Visible;
        Heading.Visibility = !_floating.ContainsKey(SerialWorkspace) && !config && LayoutWidth < 772 ? Visibility.Collapsed : Visibility.Visible;
        SerialBar.Margin = new Thickness(!_floating.ContainsKey(SerialWorkspace) && Heading.Visibility == Visibility.Visible ? 12 : 0, 0, 0, 0);
        SerialBar.ColumnSpacing = LayoutWidth < 800 ? 4 : 8;
        ParameterGlyph.Visibility = LayoutWidth < 710 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSettings(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(SettingsLayout)) { NavSettings.IsChecked = false; return; }
        HideWorkspaces();
        NavSettings.IsChecked = true;
        SettingsLayout.Visibility = Visibility.Visible;
        EnsureFlash();
        Heading.Text = "设置";
        ThemeChoice.SelectedIndex = (int)Root.RequestedTheme;
        BuildSettings();
        SyncRail();
    }

    private void ResetTools(object sender, RoutedEventArgs args)
    {
        _order = [.. DefaultTools];
        _hidden.Clear();
        _toolWidth = 380;
        ResizeDock();
        SaveLayout();
    }

    private void SaveLayout()
    {
        BuildRail();
        BuildSettings();
        SavePreferences();
    }

    private void BuildSettings()
    {
        ToolSettings.Children.Clear();
        WidthLabel.Text = $"首选面板宽度  ·  {_toolWidth} px";
        foreach (var pane in _order)
        {
            var row = new Grid { Padding = new Thickness(12, 4, 8, 4), Style = (Style)Root.Resources["Panel"] };
            string title = Tools[(int)pane].Title;
            var check = new CheckBox { Content = title, IsChecked = !_hidden.Contains(pane) };
            check.IsEnabled = check.IsChecked != true || _hidden.Count < _order.Count - 1;
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true) _hidden.Remove(pane); else _hidden.Add(pane);
                SaveLayout();
            };
            row.Children.Add(check);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (int shift in new[] { -1, 1 })
            {
                int i = _order.IndexOf(pane), j = i + shift;
                var move = new Button { Content = new FontIcon { Glyph = shift < 0 ? "\uE74A" : "\uE74B", FontSize = 13 },
                    IsEnabled = j >= 0 && j < _order.Count, Style = (Style)Root.Resources["Tool"] };
                AutomationProperties.SetName(move, (shift < 0 ? "上移" : "下移") + title);
                move.Click += (_, _) => { (_order[i], _order[j]) = (_order[j], _order[i]); SaveLayout(); };
                actions.Children.Add(move);
            }
            row.Children.Add(actions);
            ToolSettings.Children.Add(row);
        }
    }

    private void BuildRail()
    {
        ToolRail.Children.Clear();
        _rail.Clear();
        foreach (var pane in _order.Where(p => !_hidden.Contains(p)))
        {
            var (title, icon) = Tools[(int)pane];
            var label = new TextBlock { Text = title, FontSize = 13 };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(new FontIcon { Glyph = icon, FontSize = 15 });
            line.Children.Add(label);
            var button = new ToggleButton { Height = 32, MinWidth = 34, Padding = new Thickness(8, 0, 8, 0), Content = line };
            ToolTipService.SetToolTip(button, title + " · 拖出或右键独立显示");
            AutomationProperties.SetName(button, title);
            var target = DefinePane(pane);
            WatchHandle(button, target);
            button.Click += (sender, args) =>
            {
                if (FocusFloating(target.Page)) { button.IsChecked = false; return; }
                if (!_serialPlot && _tool == pane && Dock.Visibility == Visibility.Visible)
                    CloseDock(sender, args);
                else ShowTool(pane);
            };
            var dot = new Ellipse { Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 25, 178, 96)),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Width = 8, Height = 8, IsHitTestVisible = false };
            ToolRail.Children.Add(new Grid { Children = { button, dot } });
            _rail[pane] = (button, dot, label);
        }
        SizeSerialTools();
        SyncRail();
    }

    private void ArrangeSerialStrip(object sender, SizeChangedEventArgs args) => SizeSerialTools();

    private void SizeSerialTools()
    {
        // Keep every pinned tool reachable without wrapping or consuming another log row.
        bool captions = SerialToolLayout.ShowLabels(SerialStrip.ActualWidth, _rail.Count);
        foreach (var (_, _, label) in _rail.Values)
            label.Visibility = ShowFlash(captions);
    }

    private void SyncRail()
    {
        CenterEmptyArea();
        UpdateHeader();
        bool batch = _job != null && _jobName == "批量";
        SerialDot.Visibility = ShowFlash(_session != null);
        foreach (var (pane, (button, dot, _)) in _rail)
        {
            button.IsChecked = !_serialPlot && Dock.Visibility == Visibility.Visible && _tool == pane;
            bool running = pane == ToolPane.Answer && _answer != null || pane == ToolPane.Batch && batch;
            dot.Visibility = ShowFlash(running);
        }
    }
}
