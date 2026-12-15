using FluentUartAssist.Core;
using Microsoft.UI.Xaml;

namespace FluentUartAssist;

public partial class App : Application
{
    // Inno Setup checks the existence of this mutex without limiting the number of terminals.
    private static readonly Mutex Running = new(false, @"Local\doublemarkpro.FluentUartAssist.Running");
    private readonly SessionGroup<MainWindow> _windows = new();

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        GC.KeepAlive(Running);
        new MainWindow(_windows).Activate();
    }
}
