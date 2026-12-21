using Microsoft.UI.Xaml;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private BluetoothPanel? _bluetooth;

    private void OpenBluetooth(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(BluetoothLayout)) { NavBluetooth.IsChecked = false; return; }
        if (_bluetooth == null)
        {
            _bluetooth = new BluetoothPanel
            {
                IsClaimed = address => _windows.Members.Any(w => w != this && w._bluetooth?.ActiveAddress == address),
                WindowHandle = () => ActiveHandle,
                Library = history => history ? _history : _commands,
                Remember = Remember,
                SaveCommand = command => EditCommand(command),
                StateChanged = () => BluetoothDot.Visibility = ShowFlash(_bluetooth?.DeviceName != null)
            };
            BluetoothLayout.Children.Add(_bluetooth);
        }
        HideWorkspaces();
        NavBluetooth.IsChecked = true;
        BluetoothLayout.Visibility = Visibility.Visible;
        Heading.Text = "蓝牙调试";
        BluetoothTick();
        SyncRail();
    }

    private void BluetoothTick()
    {
        if (_bluetooth == null || BluetoothLayout.Visibility != Visibility.Visible) return;
        _bluetooth.Tick();
        if (InMain(BluetoothLayout)) BluetoothFooter.Text = _bluetooth.Summary;
    }
}
