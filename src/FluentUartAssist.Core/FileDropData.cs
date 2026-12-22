using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace FluentUartAssist.Core;

public static class FileDropData
{
    // Format checks belong to the destination. A shell file list may include a UNC path.
    public static string? FilePath(string path) =>
        path.Length is > 0 and <= 32767 && Path.IsPathFullyQualified(path) &&
        !path.AsSpan().ContainsAny(Path.GetInvalidPathChars()) && !Path.EndsInDirectorySeparator(path)
            ? path : null;

    // Text from a file manager must be one local drive path, optionally quoted or a file URI.
    public static string? TextPath(string text)
    {
        var path = text.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (path.AsSpan().ContainsAny('\r', '\n', '\0')) return null;
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !uri.IsFile || uri.Host.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return null;
            path = uri.LocalPath;
        }
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':')) return null;
        return FilePath(path);
    }

    private const short UnicodeText = 13, FileDrop = 15;
    private static FORMATETC Format(short id) => new()
    {
        cfFormat = id, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL
    };

    private static bool Offers(IDataObject source, short id)
    {
        var format = Format(id);
        return source.QueryGetData(ref format) == 0;
    }

    public static bool Supported(IDataObject source) => Offers(source, FileDrop) || Offers(source, UnicodeText);

    public static string? Read(IDataObject source)
    {
        // Never turn a rejected multi-selection into a single file via its text representation.
        bool files = Offers(source, FileDrop);
        if (!files && !Offers(source, UnicodeText)) return null;
        var format = Format(files ? FileDrop : UnicodeText);
        source.GetData(ref format, out var medium);
        try
        {
            nint handle = medium.unionmember;
            if (medium.tymed != TYMED.TYMED_HGLOBAL || handle == 0) return null;
            return files ? ReadFile(handle) : ReadText(handle);
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    private static string? ReadFile(nint handle)
    {
        if (DragQueryFile(handle, uint.MaxValue, null, 0) != 1) return null;
        uint length = DragQueryFile(handle, 0, null, 0);
        if (length is 0 or > 32767) return null;
        var buffer = new StringBuilder((int)length + 1);
        return DragQueryFile(handle, 0, buffer, length + 1) == length ? FilePath(buffer.ToString()) : null;
    }

    private static string? ReadText(nint handle)
    {
        nuint count = GlobalSize(handle) / sizeof(char);
        if (count is 0 or > 65536) return null;
        nint data = GlobalLock(handle);
        if (data == 0) return null;
        try
        {
            var text = Marshal.PtrToStringUni(data, (int)count);
            int end = text.IndexOf('\0');
            return end > 0 ? TextPath(text[..end]) : null;
        }
        finally { GlobalUnlock(handle); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? file, uint capacity);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
}
