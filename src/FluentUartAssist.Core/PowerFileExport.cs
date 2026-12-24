namespace FluentUartAssist.Core;

public static class PowerFileExport
{
    // Replace the chosen file only after the complete PNG or DLOG snapshot is on disk.
    public static async Task SaveAsync(Stream source, long length, string path, CancellationToken token = default)
    {
        if (length <= 0) throw new InvalidDataException("没有可保存的数据。");
        path = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.part");
        bool created = false;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                byte[] buffer = new byte[65536];
                while (length > 0)
                {
                    int n = (int)Math.Min(length, buffer.Length);
                    await source.ReadExactlyAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    length -= n;
                }
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }
}
