using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace FluentUartAssist;

internal sealed record FileDropZone(Grid Area, Func<string> Caption, Func<string?, Task> Receive,
    Func<string[], Task>? Multiple = null);

// One native registration per visible page, even when it has multiple destinations.
// XAML and OLE share the same hit test, feedback and deferred delivery.
internal sealed class FileDropPage : IDisposable
{
    private readonly Grid _page;
    private readonly Func<bool> _available;
    private readonly FileDropZone[] _zones;
    private readonly Dictionary<Grid, Border> _hints = [];
    private readonly Action<string> _reportError;
    private readonly long _visibilityToken;
    private FileDropZone? _hover;
    private FileDropTarget? _native;
    private long _generation;
    private bool _disposed;

    public FileDropPage(Grid page, DataTemplate template, Func<bool> available, Action<string> reportError, params FileDropZone[] zones)
    {
        _page = page;
        _available = available;
        _zones = zones;
        _reportError = reportError;
        foreach (var zone in zones)
        {
            var hint = (Border)template.LoadContent();
            hint.Visibility = Visibility.Collapsed;
            // Span the content so a hint never increases the height of an auto-sized toolbar.
            Grid.SetRowSpan(hint, Math.Max(1, zone.Area.RowDefinitions.Count - Grid.GetRow(hint)));
            _hints.Add(zone.Area, hint);
            zone.Area.Children.Add(hint);
        }
        _visibilityToken = page.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Sync());
        page.Loaded += Loaded;
        page.Unloaded += Unloaded;
        page.AllowDrop = true;
        page.AddHandler(UIElement.DragEnterEvent, new DragEventHandler(DragOver), true);
        page.AddHandler(UIElement.DragOverEvent, new DragEventHandler(DragOver), true);
        page.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler(DragLeave), true);
        page.AddHandler(UIElement.DropEvent, new DragEventHandler(Drop), true);
        Sync();
    }

    private void Loaded(object sender, RoutedEventArgs args) => Sync();

    private void Unloaded(object sender, RoutedEventArgs args)
    {
        // WinUI can deliver the old Unloaded after the new Loaded during reparenting.
        if (!_page.IsLoaded) Detach();
    }

    private bool Visible => !_disposed && _page.IsLoaded && _page.Visibility == Visibility.Visible && _page.XamlRoot != null;

    private void Sync()
    {
        Detach();
        if (_disposed || _page.Visibility != Visibility.Visible) return;
        // Wait until the page has moved to its final main or independent content window.
        _page.DispatcherQueue.TryEnqueue(() =>
        {
            if (Visible) _native ??= FileDropTarget.Attach(this, _page.XamlRoot);
        });
    }

    public void CancelPending()
    {
        _generation++;
        Preview(null);
    }

    public void Detach()
    {
        CancelPending();
        _native?.Dispose();
        _native = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
        _page.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityToken);
        _page.Loaded -= Loaded;
        _page.Unloaded -= Unloaded;
        _page.RemoveHandler(UIElement.DragEnterEvent, new DragEventHandler(DragOver));
        _page.RemoveHandler(UIElement.DragOverEvent, new DragEventHandler(DragOver));
        _page.RemoveHandler(UIElement.DragLeaveEvent, new DragEventHandler(DragLeave));
        _page.RemoveHandler(UIElement.DropEvent, new DragEventHandler(Drop));
        _page.AllowDrop = false;
        foreach (var (area, hint) in _hints) area.Children.Remove(hint);
    }

    internal FileDropZone? HitTest(Point point)
    {
        if (!Visible || !_available() || !_page.IsHitTestVisible) return null;
        var content = _page.XamlRoot.Content;
        if (!_page.TransformToVisual(content).TransformBounds(new Rect(0, 0, _page.ActualWidth, _page.ActualHeight)).Contains(point))
            return null;
        if (_zones is [{ Area: var area } single] && area == _page) return single;
        // A firmware card can be partially clipped by its ScrollViewer or hidden for C2000.
        var hits = VisualTreeHelper.FindElementsInHostCoordinates(point, _page);
        foreach (var zone in _zones)
            if (zone.Area.Visibility == Visibility.Visible && hits.Contains(zone.Area)) return zone;
        return null;
    }

    internal void Preview(FileDropZone? zone)
    {
        if (_hover == zone) return;
        if (_hover != null) _hints[_hover.Area].Visibility = Visibility.Collapsed;
        _hover = zone;
        if (zone == null) return;
        var hint = _hints[zone.Area];
        ((TextBlock)hint.Child).Text = "松开以" + zone.Caption();
        hint.Visibility = Visibility.Visible;
    }

    // Capture the destination at release, before reading a potentially delayed drag source.
    internal Func<string[]?, Task> BeginDrop(FileDropZone zone)
    {
        CancelPending();
        long generation = _generation;
        bool Current() => generation == _generation && Visible && _available() && zone.Area.Visibility == Visibility.Visible;
        return async paths =>
        {
            if (!Current()) return;
            try
            {
                if (paths != null && !await Task.Run(() => paths.All(File.Exists))) paths = null;
                if (!Current()) return;
                if (paths != null && zone.Multiple != null) await zone.Multiple(paths);
                else await zone.Receive(paths is [var path] ? path : null);
            }
            catch (Exception ex)
            {
                if (generation == _generation && Visible) _reportError("无法载入拖入的文件。" + ex.Message);
            }
        };
    }

    private FileDropZone? Destination(DragEventArgs args)
    {
        if (!Visible || !args.DataView.Contains(StandardDataFormats.StorageItems) &&
            (args.Handled || !args.DataView.Contains(StandardDataFormats.Text))) return null;
        var zone = (args.AllowedOperations & DataPackageOperation.Copy) != 0
            ? HitTest(args.GetPosition(_page.XamlRoot.Content)) : null;
        args.AcceptedOperation = zone == null ? DataPackageOperation.None : DataPackageOperation.Copy;
        args.Handled = true;
        return zone;
    }

    private void DragOver(object sender, DragEventArgs args)
    {
        var zone = Destination(args);
        Preview(zone);
        if (zone != null) args.DragUIOverride.Caption = zone.Caption();
    }

    private void DragLeave(object sender, DragEventArgs args) => Preview(null);

    private static async Task<string[]?> ReadAsync(DataPackageView data, bool multiple)
    {
        if (!data.Contains(StandardDataFormats.StorageItems))
            return FileDropData.TextPath(await data.GetTextAsync()) is { } text ? [text] : null;
        var items = await data.GetStorageItemsAsync();
        if (items.Count is 0 or > 128 || (!multiple && items.Count != 1)) return null;
        if (items.Any(i => !i.IsOfType(StorageItemTypes.File) || FileDropData.FilePath(i.Path) == null)) return null;
        return items.Select(i => i.Path).ToArray();
    }

    private async void Drop(object sender, DragEventArgs args)
    {
        Preview(null);
        if (Destination(args) is not { } zone) return;
        var receive = BeginDrop(zone);
        var pending = args.GetDeferral();
        string[]? paths;
        try { paths = await ReadAsync(args.DataView, zone.Multiple != null); }
        catch (Exception) { paths = null; }
        finally { pending.Complete(); }
        await receive(paths);
    }
}
