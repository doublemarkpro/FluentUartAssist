using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace FluentUartAssist.Core;

/// <summary>Keep exactly the bytes shown at confirmation. Never re-open the source after preview.</summary>
public sealed class LyLinkOfflinePackage
{
    private readonly byte[] _bytes;
    public LyLinkJob Job { get; }
    public string Name { get; }
    public string Digest { get; }
    public int Size => _bytes.Length;

    private LyLinkOfflinePackage(string path, byte[] bytes)
    {
        Name = Path.GetFileName(path);
        Job = LyLinkJob.Parse(bytes);
        _bytes = bytes;
        Digest = Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static LyLinkOfflinePackage Load(string path)
    {
        if (!path.EndsWith(".lylink", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择原始 .lylink 工程文件。");
        return new(path, FirmwareFile.ReadLimited(path, LyLinkJob.MaxLength));
    }

    internal ReadOnlySpan<byte> CheckedBytes()
    {
        if (!Job.CanDeploy || Job.AutoFlash)
            throw new InvalidOperationException("自动触发或未支持的工程选项不能部署。");
        return _bytes;
    }
}

public sealed partial class LyLinkOfflineDevice
{
    [SupportedOSPlatform("windows")]
    public void Deploy(LyLinkOfflineVolume volume, LyLinkOfflinePackage package)
    {
        var bytes = package.CheckedBytes();
        if (!string.Equals(volume.Serial, Snapshot.Serial, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("调试器与磁盘序列号不一致。");
        CheckCurrent(false);
        Attempted = true;
        volume.Write(bytes);
    }
}
