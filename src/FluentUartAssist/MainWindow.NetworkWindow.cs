using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private NetworkWindow? _networkWindow;
    private ContentDialog? _networkDialog;
    private sealed record NetworkDrag(UIElement Source, Pointer Pointer, Point Start, ToolTarget Target, Grid Host, AppWindow Owner);
    private NetworkDrag? _networkDrag;

    private void WatchHandle(UIElement handle, ToolTarget? target)
    {
        ToolTarget? Resolve() => target ?? (handle == ToolHeader ? DefinePane(_tool) : MainPage);
        if (handle is FrameworkElement element)
        {
            var menu = new MenuFlyout();
            var detach = new MenuFlyoutItem { Text = "在独立窗口中打开", Icon = new FontIcon { Glyph = "\uE8A7" } };
            detach.Click += (_, _) =>
            {
                if (Resolve() is { } current) DispatcherQueue.TryEnqueue(() => FloatTool(current, null));
            };
            menu.Items.Add(detach);
            element.ContextFlyout = menu;
        }
        handle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((sender, e) => NetworkPressed(sender, e, Resolve())), true);
        handle.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(NetworkMoved), true);
        handle.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(NetworkReleased), true);
        handle.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(NetworkCanceled), true);
        handle.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(NetworkCanceled), true);
    }

    private void NetworkPressed(object sender, PointerRoutedEventArgs e, ToolTarget? target)
    {
        if (target == null || _networkDrag != null || _exiting || _closed || _floating.ContainsKey(target.Page) ||
            target.Page == NetLayout && _networkWindow != null) return;
        // The tool pane moves with the serial terminal when the latter is detached.
        var terminal = ((UIElement)sender).XamlRoot != Root.XamlRoot ? _floating.GetValueOrDefault(SerialWorkspace)?.Window : null;
        var host = terminal?.Surface ?? Root;
        if (((UIElement)sender).XamlRoot != host.XamlRoot) return;
        var point = e.GetCurrentPoint(host);
        if (!point.Properties.IsLeftButtonPressed) return;
        var source = (UIElement)sender;
        if (source is not Microsoft.UI.Xaml.Controls.Primitives.ButtonBase && !source.CapturePointer(e.Pointer)) return;
        _networkDrag = new(source, e.Pointer, point.Position, target, host, terminal?.AppWindow ?? AppWindow);
        if (host != Root)
        {
            Root.Children.Remove(DragLayer);
            host.Children.Add(DragLayer);
        }
        ToolDragText.Text = $"松开以独立显示{target.Title}";
    }

    private void NetworkMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_networkDrag is not { } drag || drag.Pointer.PointerId != e.Pointer.PointerId) return;
        var p = e.GetCurrentPoint(drag.Host).Position;
        if (NetworkDragHint.Visibility != Visibility.Visible &&
            Math.Abs(p.X - drag.Start.X) < 8 && Math.Abs(p.Y - drag.Start.Y) < 8) return;
        NetworkDragHint.Visibility = Visibility.Visible;
        Canvas.SetLeft(NetworkDragHint, Math.Clamp(p.X + 12, 4, Math.Max(4, drag.Host.ActualWidth - 190)));
        Canvas.SetTop(NetworkDragHint, Math.Clamp(p.Y + 14, 4, Math.Max(4, drag.Host.ActualHeight - 46)));
    }

    private void NetworkReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_networkDrag is not { } drag || drag.Pointer.PointerId != e.Pointer.PointerId) return;
        var p = e.GetCurrentPoint(drag.Host).Position;
        bool moved = NetworkDragHint.Visibility == Visibility.Visible;
        CancelNetworkDrag();
        if (!moved) return;
        double scale = drag.Host.XamlRoot.RasterizationScale;
        var at = drag.Owner.Position;
        var drop = new PointInt32(at.X + (int)(p.X * scale), at.Y + (int)(p.Y * scale));
        DispatcherQueue.TryEnqueue(() => FloatTool(drag.Target, drop));
    }

    private void NetworkCanceled(object sender, PointerRoutedEventArgs e)
    {
        // A button can release its capture before the routed PointerReleased event reaches us.
        if (_networkDrag is { } drag && drag.Pointer.PointerId == e.Pointer.PointerId)
            DispatcherQueue.TryEnqueue(() => { if (ReferenceEquals(drag, _networkDrag)) CancelNetworkDrag(); });
    }

    private void CancelNetworkDrag()
    {
        var drag = _networkDrag;
        _networkDrag = null;
        NetworkDragHint.Visibility = Visibility.Collapsed;
        if (drag != null && drag.Host != Root)
        {
            drag.Host.Children.Remove(DragLayer);
            Root.Children.Add(DragLayer);
        }
        if (drag != null && drag.Source is not Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) drag.Source.ReleasePointerCapture(drag.Pointer);
    }

    private void DetachNetworkClicked(object sender, RoutedEventArgs args) =>
        DispatcherQueue.TryEnqueue(() => DetachNetwork(null));

    private void DetachNetwork(PointInt32? drop)
    {
        if (_closed || _exiting || _networkWindow != null || _networkDialog != null) return;
        InitializeNetwork();
        try
        {
            var window = _networkWindow = new NetworkWindow { Title = $"网络调试  ·  {Title}", Totals = NetCounts.Text };
            ApplyNetworkTheme();
            window.ArrangeRequested += ArrangeNetwork;
            window.DockRequested += DockNetwork;
            window.AppWindow.Closing += NetworkWindowClosing;
            var area = (drop is { } pt
                ? DisplayArea.GetFromPoint(pt, DisplayAreaFallback.Nearest)
                : DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)).WorkArea;
            double scale = Root.XamlRoot.RasterizationScale;
            var bounds = NetworkWindowLayout.Place(new(area.X, area.Y, area.Width, area.Height), scale,
                drop is { } point ? new System.Drawing.Point(point.X, point.Y) : null);
            window.AppWindow.MoveAndResize(new(bounds.X, bounds.Y, bounds.Width, bounds.Height));

            // Only the visual tree changes owners. The session, receive queue and timer remain on this dispatcher.
            NetLayout.Children.Remove(NetworkBody);
            window.Host.Children.Add(NetworkBody);
            if (NetLayout.Visibility == Visibility.Visible) ShowFallback();
            ToolTipService.SetToolTip(NavNetwork, "切换到独立的网络调试窗口");
            window.Activate();
        }
        catch (Exception ex)
        {
            if (_networkWindow is { } failed && NetworkBody.Parent == failed.Host) failed.Host.Children.Remove(NetworkBody);
            if (NetworkBody.Parent == null) NetLayout.Children.Add(NetworkBody);
            CloseNetworkWindow();
            Notify("无法独立显示网络调试。" + ex.Message);
        }
    }

    private void ApplyNetworkTheme()
    {
        if (_networkWindow is not { } window) return;
        var root = window.Surface;
        ApplyPalette(root.Resources);
        root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        root.RequestedTheme = Root.ActualTheme;
    }

    private static void RestoreWindow(Window window)
    {
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        window.Activate();
    }

    private void ArrangeNetwork()
    {
        if (_networkWindow is not { } window || _closed || _exiting) return;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = Root.XamlRoot.RasterizationScale;
        if (NetworkWindowLayout.TerminalWidth(area.Width, scale, MinimumWidth) is not int left)
        {
            window.ShowMessage("当前屏幕宽度不足以并排显示，可将窗口拖至另一台显示器。", InfoBarSeverity.Informational);
            return;
        }
        OpenTerminal(this, new());
        if (left < (SerialToolLayout.SplitWidth + 96 + (_expanded ? 96 : 0)) * scale) CloseDock(this, new());
        foreach (var target in new Window[] { this, window })
            if (target.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Restored)
                presenter.Restore();
        AppWindow.MoveAndResize(new(area.X, area.Y, left, area.Height));
        window.AppWindow.MoveAndResize(new(area.X + left, area.Y, area.Width - left, area.Height));
        window.Activate();
    }

    private void NetworkWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        DockNetwork();
    }

    private void DockNetwork()
    {
        var window = _networkWindow;
        if (window == null || _networkDialog != null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _exiting || _networkWindow != window || _networkDialog != null) return;
            window.Host.Children.Remove(NetworkBody);
            try { NetLayout.Children.Add(NetworkBody); }
            catch (Exception ex)
            {
                if (NetworkBody.Parent == null) window.Host.Children.Add(NetworkBody);
                NotifyNetwork("暂时无法收回窗口。" + ex.Message);
                return;
            }
            CloseNetworkWindow();
            OpenNetwork(this, new());
            RestoreWindow(this);
        });
    }

    private void CloseNetworkWindow()
    {
        _networkDialog?.Hide();
        if (_networkWindow is not { } window) return;
        _networkWindow = null;
        window.AppWindow.Closing -= NetworkWindowClosing;
        window.DockRequested -= DockNetwork;
        window.ArrangeRequested -= ArrangeNetwork;
        if (!_closed) ToolTipService.SetToolTip(NavNetwork, "网络调试 · 拖动可独立显示");
        window.Close();
    }

    private async Task<bool> ConfirmNetwork(string title, string message, string action)
    {
        _networkDialog = Dialog(title, message, action, NetworkBody);
        try { return await _networkDialog.ShowAsync() == ContentDialogResult.Primary; }
        finally { _networkDialog = null; }
    }

    private void NotifyNetwork(string message)
    {
        if (_networkWindow is { } window) window.ShowMessage(message, InfoBarSeverity.Error);
        else Notify(message);
    }
}
