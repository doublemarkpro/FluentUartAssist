using Microsoft.UI.Xaml;

namespace FluentUartAssist;

public partial class App : Application
{
    // Inno Setup checks the existence of this mutex without limiting the number of terminals.
    private static readonly Mutex Running = new(false, @"Local\doublemarkpro.FluentUartAssist.Running");
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        GC.KeepAlive(Running);
        _window = new MainWindow();
        _window.Activate();
    }
}
