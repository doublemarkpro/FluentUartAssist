using System.Text;
using OriginalCircuit.Altium.Serialization.Readers;

namespace FluentUartAssist.Drawings;

// Discover membership without opening any of the files named in the project.
// Unrelated designs often have identically named power rails.
internal static class DrawingProject
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string? Find(string path, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(path)!;
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
        {
            token.ThrowIfCancellationRequested();
            string? match = null;
            try
            {
                foreach (var file in dir.EnumerateFiles("*.PrjPcb"))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Contains(file, path, token)) continue;
                    // Multiple project owners at the same level are ambiguous.
                    if (match != null) return null;
                    match = file.FullName;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (match != null) return "project:" + match;
        }
        // Standalone exports may have no project file. Both the directory and
        // the base name must match, never just the net name.
        return "pair:" + Path.ChangeExtension(path, null);
    }

    private static bool Contains(FileInfo project, string path, CancellationToken token)
    {
        try
        {
            using var file = project.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 8 * 1024 * 1024) return false;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            // Older Chinese Altium projects use the local code page without a BOM.
            // Feed the reader UTF-8 so relative paths survive either file format.
            string text;
            try
            {
                using var input = new StreamReader(new MemoryStream(bytes), StrictUtf8, true);
                text = input.ReadToEnd();
            }
            catch (DecoderFallbackException)
            {
                text = CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetString(bytes);
            }
            using var utf8 = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var metadata = new PrjPcbReader().Read(utf8, token);
            foreach (var item in metadata.Documents)
            {
                if (item.DocumentPath?.Trim().Trim('"') is not { Length: > 0 } relative) continue;
                if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(relative, project.DirectoryName!), path))
                    return true;
            }
        }
        // Project metadata is optional. A bad or locked project must not block
        // opening an otherwise readable sheet or board.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or FormatException or NotSupportedException or InvalidDataException) { }
        return false;
    }
}
