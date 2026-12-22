using FluentUartAssist.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Windows.Foundation;
using Windows.Graphics;

namespace FluentUartAssist;

// OLE's POINTL is passed by value. Keep the coordinates signed for monitors left of the primary.
[ComVisible(true), Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOleDropTarget
{
    [PreserveSig] int DragEnter(IDataObject data, uint keys, PointInt32 point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, PointInt32 point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(IDataObject data, uint keys, PointInt32 point, ref uint effect);
}

// Some shell drags reach the native content window without producing a XAML DragEnter.
// Register only while the power page is displayed. Never replace another drop target.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class PowerDropTarget : IOleDropTarget, IDisposable
{
    private const uint Copy = 1;
    private readonly FrameworkElement _page;
    private readonly FrameworkElement _hint;
    private readonly Func<bool> _available;
    private readonly Action<string?> _receive;
    private nint _window;
    private bool _supported;

    private PowerDropTarget(FrameworkElement page, FrameworkElement hint, Func<bool> available, Action<string?> receive)
    {
        _page = page;
        _hint = hint;
        _available = available;
        _receive = receive;
    }

    public static PowerDropTarget? Attach(FrameworkElement page, FrameworkElement hint, Func<bool> available, Action<string?> receive)
    {
        var root = page.XamlRoot;
        var host = Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        double scale = root.RasterizationScale;
        var center = new PointInt32((int)(root.Size.Width * scale / 2), (int)(root.Size.Height * scale / 2));
        // Find the content HWND without relying on a private WinUI class name.
        const uint skipInvisible = 1, skipDisabled = 2;
        var window = ChildWindowFromPointEx(host, center, skipInvisible | skipDisabled);
        if (window == 0 || OleInitialize(0) < 0) return null;
        var target = new PowerDropTarget(page, hint, available, receive);
        try
        {
            if (RegisterDragDrop(window, target) != 0) return null;
            target._window = window;
            return target;
        }
        finally
        {
            if (target._window == 0) OleUninitialize();
        }
    }

    public void Dispose()
    {
        if (_window == 0) return;
        var window = _window;
        _window = 0;
        DragLeave();
        RevokeDragDrop(window);
        OleUninitialize();
    }

    private bool Inside(PointInt32 screen)
    {
        if (_window == 0 || !_page.IsLoaded || _page.Visibility != Visibility.Visible ||
            !_available() || _page.XamlRoot is not { } root) return false;
        var point = root.CoordinateConverter.ConvertScreenToLocal(screen);
        return _page.TransformToVisual(root.Content)
            .TransformBounds(new Rect(0, 0, _page.ActualWidth, _page.ActualHeight)).Contains(point);
    }

    public int DragEnter(IDataObject data, uint keys, PointInt32 point, ref uint effect)
    {
        try { _supported = PowerDropData.Supported(data); }
        // A drag source can disconnect or refuse a format during its COM callback.
        catch (Exception) { _supported = false; }
        return DragOver(keys, point, ref effect);
    }

    public int DragOver(uint keys, PointInt32 point, ref uint effect)
    {
        effect = _supported && (effect & Copy) != 0 && Inside(point) ? Copy : 0;
        _hint.Visibility = effect == Copy ? Visibility.Visible : Visibility.Collapsed;
        return 0;
    }

    public int DragLeave()
    {
        _supported = false;
        _hint.Visibility = Visibility.Collapsed;
        return 0;
    }

    public int Drop(IDataObject data, uint keys, PointInt32 point, ref uint effect)
    {
        bool accept = _supported && (effect & Copy) != 0 && Inside(point);
        effect = 0;
        DragLeave();
        if (!accept) return 0;
        string? path;
        try { path = PowerDropData.Read(data); }
        catch (Exception) { path = null; }
        // Release the incoming medium before starting any I/O or changing the visual tree.
        if (_page.DispatcherQueue.TryEnqueue(() =>
        {
            if (_window != 0 && _available()) _receive(path);
        }) && path != null) effect = Copy;
        return 0;
    }

    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint parent, PointInt32 point, uint flags);
    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(nint window, IOleDropTarget target);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(nint window);
}
