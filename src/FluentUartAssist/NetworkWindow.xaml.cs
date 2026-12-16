using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class NetworkWindow : Window
{
    internal Grid Surface => FrameRoot;
    internal Grid Host => Slot;
    internal string Totals { set => Counts.Text = value; }
    internal event Action? ArrangeRequested;
    internal event Action? DockRequested;

    internal NetworkWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.ico"));
        FrameRoot.Loaded += (_, _) =>
        {
            SetMinimumSize();
            FrameRoot.XamlRoot.Changed += (_, _) => SetMinimumSize();
        };
    }

    private void SetMinimumSize()
    {
        if (FrameRoot.XamlRoot is not { } root || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        presenter.PreferredMinimumWidth = (int)(NetworkWindowLayout.MinimumWidth * root.RasterizationScale);
        presenter.PreferredMinimumHeight = (int)(600 * root.RasterizationScale);
    }

    internal void ShowMessage(string text, InfoBarSeverity severity)
    {
        Message.Severity = severity;
        Message.Message = text;
        Message.IsOpen = true;
    }

    private void Arrange(object sender, RoutedEventArgs args) => ArrangeRequested?.Invoke();
    private void Dock(object sender, RoutedEventArgs args) => DockRequested?.Invoke();
}
