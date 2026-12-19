using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;

namespace FluentUartAssist;

public sealed class ComboPlacement : DependencyObject
{
    public static readonly DependencyProperty BelowProperty = DependencyProperty.RegisterAttached(
        "Below", typeof(bool), typeof(ComboPlacement), new PropertyMetadata(false, OnPreference));

    public static bool GetBelow(DependencyObject obj) => (bool)obj.GetValue(BelowProperty);
    public static void SetBelow(DependencyObject obj, bool value) => obj.SetValue(BelowProperty, value);

    private static void OnPreference(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not ComboBox box) return;
        box.DropDownOpened -= Opened;
        if ((bool)args.NewValue) box.DropDownOpened += Opened;
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref Windows.Graphics.PointInt32 point);

    private static (double Top, double Bottom) Available(XamlRoot root, Popup popup)
    {
        if (popup.IsConstrainedToRootBounds) return (0, root.Size.Height);
        var id = root.ContentIslandEnvironment.AppWindowId;
        var origin = new Windows.Graphics.PointInt32();
        if (!ClientToScreen(Win32Interop.GetWindowFromWindowId(id), ref origin)) return (0, root.Size.Height);
        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Nearest).WorkArea;
        return ((area.Y - origin.Y) / root.RasterizationScale, (area.Y + area.Height - origin.Y) / root.RasterizationScale);
    }

    private static void Opened(object? sender, object args)
    {
        if (sender is not ComboBox box) return;
        // Wait for the native ComboBox to measure and scroll its selection, including editable boxes.
        box.DispatcherQueue.TryEnqueue(() =>
        {
            if (!box.IsDropDownOpen || box.XamlRoot is not { } root) return;
            var popup = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).FirstOrDefault(p =>
                p.Child is FrameworkElement { Name: "PopupBorder" } ||
                p.Child is Canvas canvas && canvas.Children.OfType<FrameworkElement>().Any(c => c.Name == "PopupBorder"));
            if (popup?.Child is not FrameworkElement list) return;
            void Position()
            {
                if (!box.IsDropDownOpen || !popup.IsOpen || box.XamlRoot != root || list.ActualHeight < 1) return;
                var bounds = box.TransformToVisual(root.Content).TransformBounds(new Rect(0, 0, box.ActualWidth, box.ActualHeight));
                var (top, bottom) = Available(root, popup);
                double below = bottom - bounds.Bottom - 6;
                double above = bounds.Top - top - 6;
                double y = below >= list.ActualHeight ? bounds.Bottom + 2 :
                    above >= list.ActualHeight ? bounds.Top - list.ActualHeight - 2 :
                    Math.Clamp(bounds.Bottom, top, Math.Max(top, bottom - list.ActualHeight));
                double delta = y - list.TransformToVisual(root.Content).TransformPoint(new Point()).Y;
                if (Math.Abs(delta) > 0.5) popup.VerticalOffset += delta;
            }
            if (list.ActualHeight > 0) Position();
            else
            {
                void Measured(object sender, SizeChangedEventArgs e)
                {
                    list.SizeChanged -= Measured;
                    Position();
                }
                list.SizeChanged += Measured;
            }
        });
    }
}
