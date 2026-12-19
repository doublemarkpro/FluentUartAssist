using System.Runtime.InteropServices;

namespace FluentUartAssist;

internal static class SystemFonts
{
    private static readonly Lazy<string[]> Installed = new(() => Enumerate(1));
    private static readonly Lazy<string[]> Han = new(() => Enumerate(134, 136));
    public static string[] Names => Installed.Value;
    public static string[] Chinese => Han.Value;

    // GDI LOGFONTW. Passing DEFAULT_CHARSET and an empty face lists the installed families.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LogFont
    {
        public int Height, Width, Escapement, Orientation, Weight;
        public byte Italic, Underline, StrikeOut, Charset, OutPrecision, ClipPrecision, Quality, PitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Face;
    }

    private delegate int FontCallback(ref LogFont font, nint metric, uint type, nint data);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int EnumFontFamiliesExW(nint dc, ref LogFont filter, FontCallback callback, nint data, uint flags);

    private static string[] Enumerate(params byte[] charsets)
    {
        var names = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase) { "Microsoft YaHei UI" };
        if (charsets.Contains((byte)1)) names.UnionWith(new[] { "Consolas", "Segoe UI" });
        var dc = GetDC(0);
        if (dc == 0) return [.. names];
        try
        {
            int Collect(ref LogFont font, nint metric, uint type, nint data)
            {
                if (!string.IsNullOrWhiteSpace(font.Face) && !font.Face.StartsWith('@')) names.Add(font.Face);
                return 1;
            }
            foreach (byte code in charsets)
            {
                var filter = new LogFont { Charset = code, Face = "" };
                EnumFontFamiliesExW(dc, ref filter, Collect, 0, 0);
            }
        }
        finally { ReleaseDC(0, dc); }
        return [.. names];
    }
}
