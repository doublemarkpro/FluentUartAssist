namespace FluentUartAssist.Drawings;

public static class DrawingFiles
{
    public static bool SupportsLaunch(string path) => AltiumDrawing.Supports(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".gbr" or ".ger" or ".grb" or ".gtl" or ".gbl"
            or ".gto" or ".gbo" or ".gts" or ".gbs" or ".gko" or ".gm1" or ".drl" or ".xln" or ".gtp" or ".gbp";

    // Keep a multi-selection of Gerber/drill layers together. Independent archives and
    // Altium documents each get their own tab, even when they share the same basename.
    public static IEnumerable<string[]> Group(IEnumerable<string> paths) =>
        paths.Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(p => AltiumDrawing.Supports(p) || p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? "file:" + p : "folder:" + Path.GetDirectoryName(p), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.ToArray());
}
