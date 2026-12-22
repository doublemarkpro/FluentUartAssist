using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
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

    // WinUI swaps the selected content for an empty placeholder until the popup closes.
    // Keep a separate, non-interactive presenter in the same template cell while open.
    private static void ShowSelection(ComboBox box)
    {
        if (box.IsEditable || VisualTreeHelper.GetChildrenCount(box) == 0 ||
            VisualTreeHelper.GetChild(box, 0) is not Grid grid ||
            grid.FindName("ContentPresenter") is not ContentPresenter original) return;

        var preview = new ContentPresenter
        {
            IsHitTestVisible = false, Margin = original.Margin,
            HorizontalAlignment = original.HorizontalAlignment, VerticalAlignment = original.VerticalAlignment,
            FontSize = box.FontSize, FontFamily = box.FontFamily, FontWeight = box.FontWeight
        };
        AutomationProperties.SetAccessibilityView(preview, AccessibilityView.Raw);
        Grid.SetColumn(preview, Grid.GetColumn(original));
        Grid.SetRow(preview, Grid.GetRow(original));
        void Refresh()
        {
            var value = box.SelectedItem is ComboBoxItem item ? item.Content : box.SelectedItem;
            preview.ContentTemplate = value == null ? null : box.ItemTemplate;
            preview.Content = value switch
            {
                TextBlock text => text.Text,
                UIElement element => AutomationProperties.GetName(element),
                _ => value ?? box.PlaceholderText
            };
            preview.Foreground = value == null ? box.PlaceholderForeground ?? box.Foreground : box.Foreground;
        }
        void Changed(object sender, SelectionChangedEventArgs args) => Refresh();
        void Closed(object? sender, object args)
        {
            box.DropDownClosed -= Closed;
            box.SelectionChanged -= Changed;
            grid.Children.Remove(preview);
        }
        Refresh();
        grid.Children.Add(preview);
        box.DropDownClosed += Closed;
        box.SelectionChanged += Changed;
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref Windows.Graphics.PointInt32 point);

    private static Rect WorkArea(XamlRoot root, Popup popup)
    {
        var window = new Rect(0, 0, root.Size.Width, root.Size.Height);
        if (popup.IsConstrainedToRootBounds) return window;
        var id = root.ContentIslandEnvironment.AppWindowId;
        var origin = new Windows.Graphics.PointInt32();
        if (!ClientToScreen(Win32Interop.GetWindowFromWindowId(id), ref origin)) return window;
        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Nearest).WorkArea;
        double scale = root.RasterizationScale;
        return new Rect((area.X - origin.X) / scale, (area.Y - origin.Y) / scale,
            area.Width / scale, area.Height / scale);
    }

    private static void Opened(object? sender, object args)
    {
        if (sender is not ComboBox box || box.XamlRoot is not { } root ||
            VisualTreeHelper.GetChildrenCount(box) == 0 ||
            VisualTreeHelper.GetChild(box, 0) is not FrameworkElement template ||
            template.FindName("Popup") is not Popup popup ||
            template.FindName("PopupBorder") is not FrameworkElement list) return;
        ShowSelection(box);

        // Headers and descriptions are outside the input. Anchor to the visible field,
        // and measure its own flyout border, regardless of the native Canvas wrapper.
        var field = template.FindName("Background") as FrameworkElement ?? box;
        double maxHeight = box.MaxDropDownHeight;
        bool limited = false;
        const double gap = 2;
        bool queued = false, closed = false;
        void Schedule()
        {
            if (queued || closed) return;
            queued = box.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Position);
        }

        void Position()
        {
            queued = false;
            if (closed || !box.IsDropDownOpen || !popup.IsOpen || box.XamlRoot != root || list.ActualHeight < 1) return;
            var bounds = field.TransformToVisual(root.Content).TransformBounds(new Rect(0, 0, field.ActualWidth, field.ActualHeight));
            var area = WorkArea(root, popup);
            double below = area.Bottom - bounds.Bottom - gap;
            double above = bounds.Top - area.Top - gap;
            // Keep the menu below whenever at least three rows fit.
            bool down = below >= Math.Min(124, list.ActualHeight) || below >= above;
            double room = Math.Floor(down ? below : above) - gap;
            if (!limited && room > 0 && list.ActualHeight > room)
            {
                limited = true;
                box.MaxDropDownHeight = room;
                Schedule();
                return;
            }

            double x = Math.Clamp(bounds.Left, area.Left, Math.Max(area.Left, area.Right - list.ActualWidth));
            double y = down ? bounds.Bottom + gap : bounds.Top - gap - list.ActualHeight;
            var current = list.TransformToVisual(root.Content).TransformPoint(new Point());
            double tolerance = 0.5 / root.RasterizationScale;
            if (Math.Abs(x - current.X) > tolerance) popup.HorizontalOffset += x - current.X;
            if (Math.Abs(y - current.Y) > tolerance) popup.VerticalOffset += y - current.Y;

            // The default CarouselPanel scrolls in items, not pixels. After shortening
            // the list its original scroll offset can leave the selected row clipped.
            if (limited && box.ItemsPanelRoot is CarouselPanel &&
                list is Border { Child: ScrollViewer scroll } && scroll.ViewportHeight >= 1 &&
                box.SelectedIndex >= scroll.VerticalOffset + scroll.ViewportHeight)
            {
                scroll.ChangeView(null, box.SelectedIndex + 1 - scroll.ViewportHeight, null, true);
            }
        }

        void Measured(object sender, SizeChangedEventArgs args) => Schedule();
        void Closed(object? sender, object args)
        {
            closed = true;
            box.DropDownClosed -= Closed;
            list.SizeChanged -= Measured;
            if (limited) box.MaxDropDownHeight = maxHeight;
        }
        list.SizeChanged += Measured;
        box.DropDownClosed += Closed;
        // WinUI may scroll to the selection after the first measure, especially for editable boxes.
        Schedule();
    }
}
