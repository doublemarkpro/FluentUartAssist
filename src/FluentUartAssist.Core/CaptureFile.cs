namespace FluentUartAssist.Core;

public enum CaptureFormat { Text, Hex, RawRx }

public static class CaptureFile
{
    public static string Extension(CaptureFormat format) => format == CaptureFormat.RawRx ? ".bin" : ".txt";

    public static FileStream Create(string folder, int slot, string port, DateTime start, CaptureFormat format)
    {
        if (!Path.IsPathFullyQualified(folder) || port.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("请在设置中重新选择记录目录。");
        string name = FormattableString.Invariant($"UART-{slot}-{port}-{start:yyyyMMdd-HHmmss-fff}");
        for (int i = 0; ; i++)
        {
            string suffix = i == 0 ? "" : $"-{i}";
            string path = Path.Combine(folder, name + suffix + Extension(format));
            try
            {
                return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, true);
            }
            catch (IOException) when (i < 99 && File.Exists(path)) { }
        }
    }
}
