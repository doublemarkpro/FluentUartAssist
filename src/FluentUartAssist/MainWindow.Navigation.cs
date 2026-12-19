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
        [ToolPane.Library, ToolPane.Batch, ToolPane.Answer, ToolPane.Check, ToolPane.Ascii];
    private List<ToolPane> _order = [];
    private HashSet<ToolPane> _hidden = [];
    private readonly Dictionary<ToolPane, (ToggleButton Button, Ellipse Dot)> _rail = [];
    private int _toolWidth;
    private bool _draggingDock;

    private void LoadLayout(Preferences prefs)
    {
        _toolWidth = Math.Clamp(prefs.ToolWidth, 380, 720);
        _order = DefaultTools.OrderBy(p =>
        {
            int i = Array.IndexOf(prefs.ToolOrder?.Split(',') ?? [], p.ToString());
            return i < 0 ? int.MaxValue : i;
        }).ToList();
        _hidden = DefaultTools.Where(p => (prefs.HiddenTools?.Split(',') ?? []).Contains(p.ToString())).ToHashSet();
        if (_hidden.Count == _order.Count) _hidden.Clear();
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
        if (SettingsLayout.Visibility == Visibility.Visible) ThemeChoice.SelectedIndex = (int)Root.RequestedTheme;
        CheckedBadge.Visibility = NavUpdate.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        bool terminal = TerminalLayout.Visibility == Visibility.Visible;
        bool focused = terminal && FocusLog.IsChecked == true;
        WorkspaceHeader.Height = SettingsLayout.Visibility == Visibility.Visible || UpdateLayout.Visibility == Visibility.Visible ? 70 : 52;
        TerminalLayout.Margin = new Thickness(0, focused ? 6 : 0, 0, 0);
        FocusIcon.Glyph = focused ? "\uE73F" : "\uE740";
        bool bus = BusLayout.Visibility == Visibility.Visible;
        if (bus && SlaveSelected) SlaveLink.Content = Root.ActualWidth < 730 ? "联调…" : "主站联调…";
        bool network = NetLayout.Visibility == Visibility.Visible;
        NetworkGrip.Visibility = FloatNetwork.Visibility = NetCounts.Visibility = network ? Visibility.Visible : Visibility.Collapsed;
        bool logic = LogicLayout.Visibility == Visibility.Visible;
        LogicHeading.Text = Root.ActualWidth < 750 ? "逻辑" : "逻辑分析仪";
        LogicFile.Visibility = Root.ActualWidth < 780 ? Visibility.Collapsed : Visibility.Visible;
        LogicFooter.Visibility = logic ? Visibility.Visible : Visibility.Collapsed;
        bool power = PowerLayout.Visibility == Visibility.Visible;
        PowerFooter.Visibility = power ? Visibility.Visible : Visibility.Collapsed;
        SerialFooter.Visibility = bus || network || logic || power ? Visibility.Collapsed : Visibility.Visible;
        BusFooter.Visibility = bus ? Visibility.Visible : Visibility.Collapsed;
        TcpBar.Visibility = bus && !SlaveSelected && !PointSelected && BusSource.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        bool config = network || (bus && PointSelected) || (bus && (SlaveSelected ? SlaveProtocol.SelectedIndex == 0 : BusSource.SelectedIndex is 0 or 3))
            || SettingsLayout.Visibility == Visibility.Visible || UpdateLayout.Visibility == Visibility.Visible;
        bool compactBus = bus && config && TcpBar.Visibility == Visibility.Collapsed &&
            (Root.ActualHeight < 730 || Root.ActualWidth < 760);
        WorkspaceHeader.Visibility = focused || compactBus || logic || power || FlashLayout.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        BusLayout.Margin = new Thickness(0, compactBus ? 6 : 0, 0, 0);
        SerialBar.Visibility = config ? Visibility.Collapsed : Visibility.Visible;
        ConnectedState.Visibility = config || Root.ActualWidth < 910 ? Visibility.Collapsed : Visibility.Visible;
        Heading.Visibility = !config && Root.ActualWidth < 772 ? Visibility.Collapsed : Visibility.Visible;
        SerialBar.Margin = new Thickness(Heading.Visibility == Visibility.Visible ? 12 : 0, 0, 0, 0);
        SerialBar.ColumnSpacing = Root.ActualWidth < 800 ? 4 : 8;
        ParameterGlyph.Visibility = Root.ActualWidth < 710 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSettings(object sender, RoutedEventArgs args)
    {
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
            var button = new ToggleButton { Width = 40, Height = 40, Padding = new Thickness(0), Content = new FontIcon { Glyph = icon, FontSize = 17 } };
            ToolTipService.SetToolTip(button, title);
            AutomationProperties.SetName(button, title);
            button.Click += (sender, args) =>
            {
                if (TerminalLayout.Visibility == Visibility.Visible && _tool == pane && Dock.Visibility == Visibility.Visible)
                    CloseDock(sender, args);
                else { OpenTerminal(sender, args); ShowTool(pane); }
            };
            var dot = new Ellipse { Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 25, 178, 96)),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Width = 9, Height = 9, IsHitTestVisible = false };
            ToolRail.Children.Add(new Grid { Children = { button, dot } });
            _rail[pane] = (button, dot);
        }
        SyncRail();
    }

    private void SyncRail()
    {
        CenterEmptyArea();
        UpdateHeader();
        foreach (var (pane, (button, dot)) in _rail)
        {
            button.IsChecked = TerminalLayout.Visibility == Visibility.Visible && Dock.Visibility == Visibility.Visible && _tool == pane;
            bool running = pane == ToolPane.Answer && _answer != null || pane == ToolPane.Batch && _job != null && _jobName == "批量";
            dot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
