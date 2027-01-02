using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private LyLinkPanel? _lyLink;

    private void OpenLyLink(object sender, RoutedEventArgs args)
    {
        if (_closed || _exiting) return;
        if (FocusFloating(LyLinkLayout)) { NavLyLink.IsChecked = false; return; }
        if (_lyLink == null)
        {
            _lyLink = new LyLinkPanel
            {
                IsClaimed = serial => _windows.Members.Any(w => w != this &&
                    string.Equals(w._lyLink?.ActiveSerial, serial, StringComparison.OrdinalIgnoreCase)),
                StateChanged = LyLinkStateChanged,
                IsPortInUse = port => _windows.Owner(port) != null,
                ScopeSerialSource = () => (_session, _vm.Log),
                OpenTerminal = OpenLyLinkTerminal
            };
            LyLinkLayout.Children.Insert(0, _lyLink); // Keep the file-drop hint above the panel.
        }
        HideWorkspaces();
        NavLyLink.IsChecked = true;
        LyLinkLayout.Visibility = Visibility.Visible;
        NavLyLink.StartBringIntoView();
        Heading.Text = "LY-Link 管理";
        LyLinkStateChanged();
        SyncRail();
    }

    private void LyLinkStateChanged()
    {
        if (_closed || _exiting) return;
        string? serial = _lyLink?.ActiveSerial;
        LyLinkDot.Visibility = ShowFlash(serial != null);
        LyLinkFooter.Text = serial == null ? "LY-Link  ·  未连接" : $"LY-Link  ·  Control HID  ·  {serial}";
    }

    // Switch to the owner of this COM port or preselect it. Never open or close a serial session here.
    private void OpenLyLinkTerminal(string port) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _exiting || string.IsNullOrWhiteSpace(port)) return;
        var window = _windows.Owner(port) ?? this;
        if (window._closed || window._exiting || window._busy || !window._ready)
        {
            Notify("请等待串口会话完成连接切换。", InfoBarSeverity.Informational);
            return;
        }
        if (window._session is { } live)
        {
            if (!port.Equals(live.Options.PortName, StringComparison.OrdinalIgnoreCase))
            {
                Notify($"当前会话正在使用 {live.Options.PortName}。请新建会话或先断开，再选择 {port}。", InfoBarSeverity.Informational);
                return;
            }
        }
        else
        {
            if (!window._names.TryGetValue(port, out var label))
            {
                window.RefreshPorts(window.Refresh, null);
                Notify($"串口列表中未找到 {port}，正在刷新。请确认设备已连接后重试。", InfoBarSeverity.Informational);
                return;
            }
            window.Ports.SelectedItem = label;
            window._focusLog = false;
        }
        window.ShowSerial(false);
        if (!window._floating.ContainsKey(window.SerialWorkspace)) RestoreWindow(window);
    });

    // Reparenting for a floating tool also raises Unloaded. Only the session owner ends a connection.
    private void DisposeLyLink()
    {
        _lyLink?.Dispose();
        _lyLink = null;
    }
}
