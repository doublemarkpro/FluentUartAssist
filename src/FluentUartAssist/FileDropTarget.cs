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
// Never replace a target that already owns the content HWND.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class FileDropTarget(FileDropPage page, XamlRoot root) : IOleDropTarget, IDisposable
{
    private const uint Copy = 1;
    private nint _window;
    private bool _supported;

    public static FileDropTarget? Attach(FileDropPage page, XamlRoot root)
    {
        var host = Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        double scale = root.RasterizationScale;
        var center = new PointInt32((int)(root.Size.Width * scale / 2), (int)(root.Size.Height * scale / 2));
        // Find the content HWND without relying on a private WinUI class name.
        const uint skipInvisible = 1, skipDisabled = 2;
        var window = ChildWindowFromPointEx(host, center, skipInvisible | skipDisabled);
        if (window == 0 || OleInitialize(0) < 0) return null;
        var target = new FileDropTarget(page, root);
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

    private FileDropZone? Destination(PointInt32 screen, uint effect) =>
        _window != 0 && _supported && (effect & Copy) != 0
            ? page.HitTest(root.CoordinateConverter.ConvertScreenToLocal(screen)) : null;

    public int DragEnter(IDataObject data, uint keys, PointInt32 point, ref uint effect)
    {
        try { _supported = FileDropData.Supported(data); }
        // A drag source can disconnect or refuse a format during its COM callback.
        catch (Exception) { _supported = false; }
        return DragOver(keys, point, ref effect);
    }

    public int DragOver(uint keys, PointInt32 point, ref uint effect)
    {
        var zone = Destination(point, effect);
        page.Preview(zone);
        effect = zone == null ? 0 : Copy;
        return 0;
    }

    public int DragLeave()
    {
        _supported = false;
        page.Preview(null);
        return 0;
    }

    public int Drop(IDataObject data, uint keys, PointInt32 point, ref uint effect)
    {
        var zone = Destination(point, effect);
        effect = 0;
        DragLeave();
        if (zone == null) return 0;
        var receive = page.BeginDrop(zone);
        string[]? paths;
        try { paths = FileDropData.ReadPaths(data, zone.Multiple != null); }
        catch (Exception) { paths = null; }
        // Release the incoming medium before starting any I/O or changing the visual tree.
        if (zone.Area.DispatcherQueue.TryEnqueue(async () => await receive(paths)) && paths != null) effect = Copy;
        return 0;
    }

    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint parent, PointInt32 point, uint flags);
    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(nint window, IOleDropTarget target);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(nint window);
}
