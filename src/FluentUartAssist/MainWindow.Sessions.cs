using FluentUartAssist.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const int MinimumWidth = 640;
    private readonly SessionGroup<MainWindow> _windows;
    private readonly int _slot;
    private readonly WindowId? _launchFrom;
    private string _sessionName;
    private string SessionTitle => _sessionName.Length == 0 ? $"会话 {_slot}" : $"{_slot} · {_sessionName}";
    private string LogFileName(string type) => $"UART-{_slot}-{type}-{DateTime.Now:yyyyMMdd-HHmmss}";

    private void UpdateSessionTitle()
    {
        string port = _session == null ? "" : "  ·  " + _session.Options.PortName;
        SessionLabel.Text = SessionTitle;
        ActivePort.Text = _session?.Options.PortName ?? "";
        ActivePort.Visibility = _session == null ? Visibility.Collapsed : Visibility.Visible;
        Title = $"{SessionTitle}{port}  —  FluentBench";
        foreach (var view in _floating.Values) view.Window.Title = view.Target.Title + "  ·  " + Title;
        if (_networkWindow != null) _networkWindow.Title = $"网络调试  ·  {Title}";
        WindowCount.Text = _windows.Count > 1 ? $"({_windows.Count})" : "";
    }

    private void UpdateSessionLabels()
    {
        foreach (var window in _windows.Members)
        {
            if (!window._ready || window._closed) continue;
            window.UpdateConnection();
            if (window._sessionRows.Count > 0) window.BuildSessionList();
        }
    }

    private void NewSession(object sender, RoutedEventArgs args)
    {
        if (_closed || _exiting) return;
        SessionFlyout.Hide();
        new MainWindow(_windows, this).Activate();
    }

    private void ShowSession(MainWindow target)
    {
        SessionFlyout.Hide();
        // Finish the current button/key event before WinUI transfers keyboard focus across XAML roots.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (target._closed || target._exiting) return;
            if (target.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            target.Activate();
        });
    }

    private void CycleSession(bool previous)
    {
        var windows = _windows.Members.Where(w => !w._closed && !w._exiting).ToList();
        if (windows.Count < 2) return;
        int index = (windows.IndexOf(this) + (previous ? -1 : 1) + windows.Count) % windows.Count;
        ShowSession(windows[index]);
    }

    private async void RenameSession(object sender, RoutedEventArgs args)
    {
        SessionFlyout.Hide();
        var name = new TextBox { Header = "会话名称", MaxLength = 24, Text = _sessionName,
            PlaceholderText = "例如 主控板、传感器" };
        var panel = new StackPanel { Spacing = 10, Width = 326, Children =
        {
            name, new TextBlock { Text = $"名称和参数随会话编号保存。留空恢复「会话 {_slot}」。", TextWrapping = TextWrapping.Wrap, FontSize = 13 }
        }};
        var dialog = Dialog("重命名当前会话", panel, "保存");
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _exiting || _closed) return;
        _sessionName = name.Text.Trim();
        UpdateSessionLabels();
        SavePreferences();
    }

    private void ArrangeWith(MainWindow other)
    {
        SessionFlyout.Hide();
        if (other._closed || other._exiting) return;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int split = area.Width / 2;
        if (split < Math.Ceiling(MinimumWidth * Root.XamlRoot.RasterizationScale))
        {
            Notify($"当前屏幕宽度不足。并排显示需要至少 {MinimumWidth * 2} 个有效像素，可用 Ctrl+Tab 切换会话。", InfoBarSeverity.Informational);
            return;
        }
        foreach (var window in new[] { this, other })
            if (window.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Restored)
                presenter.Restore();
        AppWindow.MoveAndResize(new(area.X, area.Y, split, area.Height));
        other.AppWindow.MoveAndResize(new(area.X + split, area.Y, area.Width - split, area.Height));
        other.Activate();
        Activate();
    }

    private sealed record SessionRow(MainWindow Window, TextBlock Status, TextBlock Totals);
    private readonly List<SessionRow> _sessionRows = [];
    private long _refreshSessionsAt;

    private void SessionsOpening(object sender, object args) => BuildSessionList();
    private void SessionsClosed(object sender, object args)
    {
        _sessionRows.Clear();
        SessionList.Children.Clear();
    }

    private void BuildSessionList()
    {
        _sessionRows.Clear();
        SessionList.Children.Clear();
        SessionsTitle.Text = $"调试会话  ·  {_windows.Count}";
        foreach (var window in _windows.Members.Where(w => !w._closed))
        {
            bool current = window == this;
            var status = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            var totals = new TextBlock { FontSize = 12, Opacity = 0.76, TextTrimming = TextTrimming.CharacterEllipsis };
            var title = new TextBlock { Text = window.SessionTitle, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis };
            var content = new StackPanel { Spacing = 2, Children = { title, status, totals } };
            var button = new Button { Style = (Style)Root.Resources["Tool"], Padding = new Thickness(10, 7, 6, 7),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = content };
            AutomationProperties.SetName(button, (current ? "当前窗口 " : "切换到 ") + window.SessionTitle);
            button.Click += (_, _) => ShowSession(window);
            var row = new Grid { ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, Children = { button } };
            if (current)
            {
                row.Background = Workspace.Background;
                row.CornerRadius = new CornerRadius(6);
                var mark = new TextBlock { Text = "当前", Style = (Style)Root.Resources["Caption"], Margin = new Thickness(10) };
                Grid.SetColumn(mark, 1);
                row.Children.Add(mark);
            }
            else
            {
                var tile = new Button { Content = "并排", VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(9, 4, 9, 4) };
                AutomationProperties.SetName(tile, "与 " + window.SessionTitle + " 并排");
                ToolTipService.SetToolTip(tile, "当前窗口置左，该会话置右");
                tile.Click += (_, _) => ArrangeWith(window);
                Grid.SetColumn(tile, 1);
                row.Children.Add(tile);
            }
            SessionList.Children.Add(row);
            _sessionRows.Add(new(window, status, totals));
        }
        RefreshSessionRows();
    }

    private void RefreshSessionRows()
    {
        _refreshSessionsAt = Environment.TickCount64 + 400;
        foreach (var (window, status, totals) in _sessionRows)
        {
            if (window._closed) continue;
            var state = window._vm.Log.State;
            string detail = window._session?.Options is { } port
                ? port.IsLocal ? PortOptions.Local : $"{port.PortName}  ·  {port.BaudRate}  ·  {port.Summary}"
                : window.SelectedPort ?? "未选择串口";
            string task = window._job != null ? "  ·  " + window._jobName : window._answer != null ? "  ·  应答" : "";
            if (window._record != null) task += "  ·  记录中";
            status.Text = $"{window.StateLabel.Text}  ·  {detail}{task}";
            status.Foreground = window._session == null ? SessionLabel.Foreground : RxMark.Foreground;
            totals.Text = $"RX  {state.Rx:N0} B      TX  {state.Tx:N0} B";
            if (window._bluetooth?.DeviceName is { } name)
            {
                status.Text = $"蓝牙 · {name}  ·  {status.Text}";
                status.Foreground = RxMark.Foreground;
                if (window._session == null) totals.Text = window._bluetooth.Summary;
            }
            if (window._lyLink?.ActiveSerial is { } serial)
            {
                status.Text = $"LY-Link · {serial}  ·  {status.Text}";
                status.Foreground = RxMark.Foreground;
            }
        }
    }
}
