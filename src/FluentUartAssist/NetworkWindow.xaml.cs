using FluentUartAssist.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class NetworkWindow : Window
{
    internal Grid Surface => FrameRoot;
    internal Grid Host => Slot;
    internal Grid Extra => Accessory;
    private int _minimum = NetworkWindowLayout.MinimumWidth;

    internal void Configure(string name, bool pane, bool terminal)
    {
        _minimum = pane ? 420 : 640;
        Counts.Text = name;
        Counts.FontSize = 19;
        Counts.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        PairLabel.Text = "与主窗口并排";
        ToolTipService.SetToolTip(PairAction, "并排显示主窗口和当前工具");
        if (terminal) Accessory.Margin = new Thickness(0, 0, 0, 4);
    }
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
        presenter.PreferredMinimumWidth = (int)(_minimum * root.RasterizationScale);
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
