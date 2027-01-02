using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FluentUartAssist.Core;

/// <summary>Physical USB parent → USB storage disk → one mounted removable volume. Never match a label.</summary>
public sealed record LyLinkOfflineVolume(string Serial, string DiskInstance, uint Disk, uint Partition,
    string Drive, string Volume)
{
    private const string Usb = @"USB\VID_CAFE&PID_4011";
    private const string Cfg = "cfgmgr32.dll", Kernel = "kernel32.dll";
    [StructLayout(LayoutKind.Sequential)]
    private struct StorageNumber { public uint Type, Disk, Partition; }
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport(Cfg)] private static extern uint CM_Get_Child(out uint child, uint parent, uint flags);
    [DllImport(Cfg)] private static extern uint CM_Get_Sibling(out uint sibling, uint node, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, int length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid id, string instance, int flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_Interface_ListW(ref Guid id, string instance, [Out] char[] names, uint length, int flags);
    [DllImport(Kernel, CharSet = CharSet.Unicode)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder buffer, int size);
    [DllImport(Kernel, CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder text, int size, uint flags);
    [DllImport(Kernel, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint attributes, uint creation, uint flags, nint template);
    [DllImport(Kernel)] private static extern bool DeviceIoControl(SafeFileHandle file, uint code, nint input, int size,
        out StorageNumber output, int outputSize, out int returned, nint overlapped);

    private static IEnumerable<(uint Node, string Id)> Children(uint parent)
    {
        if (CM_Get_Child(out uint child, parent, 0) != 0) yield break;
        var name = new StringBuilder(256);
        do
        {
            if (CM_Get_Device_IDW(child, name.Clear(), name.Capacity, 0) != 0)
                throw new IOException("无法核对 USB 子接口。");
            yield return (child, name.ToString());
        } while (CM_Get_Sibling(out child, child, 0) == 0);
    }

    private static string DiskPath(string instance)
    {
        var diskClass = new Guid("53F56307-B6BF-11D0-94F2-00A0C91EFB8B");
        if (CM_Get_Device_Interface_List_SizeW(out uint n, ref diskClass, instance, 0) == 0 && n is >= 2 and <= 65536)
        {
            var buffer = new char[n];
            if (CM_Get_Device_Interface_ListW(ref diskClass, instance, buffer, n, 0) == 0 &&
                new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries) is [var path])
                return path;
        }
        throw new IOException("调试器磁盘接口未就绪或不唯一。");
    }

    // IOCTL_STORAGE_GET_DEVICE_NUMBER needs no read access to the raw disk.
    private static StorageNumber? Number(string path)
    {
        using var handle = CreateFileW(path, 0, 3, 0, 3, 0, 0);
        return !handle.IsInvalid && DeviceIoControl(handle, 0x2D1080, 0, 0, out var n, 12, out int written, 0) &&
            written == 12 && n.Type == 7 && n.Disk != uint.MaxValue ? n : null;
    }

    internal static LyLinkOfflineVolume Unique(string serial, string instance, uint disk, IEnumerable<LyLinkOfflineVolume> volumes)
    {
        var matches = volumes.Where(v => v.Disk == disk && v.DiskInstance == instance && v.Serial == serial).ToArray();
        if (matches is not [var found] || disk == uint.MaxValue ||
            !instance.StartsWith(@"USBSTOR\DISK", StringComparison.OrdinalIgnoreCase) ||
            found.Drive is not [>= 'A' and <= 'Z', ':', '\\'] ||
            !found.Volume.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
            !found.Volume.EndsWith(@"}\", StringComparison.Ordinal) ||
            !Guid.TryParseExact(found.Volume.AsSpan(10, found.Volume.Length - 11), "B", out _))
            throw new IOException("未能从所选 USB 调试器唯一定位可移动卷，已阻止部署。");
        return found;
    }

    [SupportedOSPlatform("windows")]
    public static LyLinkOfflineVolume Find(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial.Length > 128 || serial.Any(c => c < 33 || c > 126 || c is '\\' or '/') ||
            LyLinkHid.Scan().Count(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase)) != 1 ||
            CM_Locate_DevNodeW(out uint parent, Usb + @"\" + serial, 0) != 0)
            throw new IOException("无法唯一确认本地 LY-Link 的序列号和 USB 父设备。");
        var disks = Children(parent)
            .Where(c => c.Id.StartsWith(Usb + "&MI_", StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => Children(c.Node))
            .Where(d => d.Id.StartsWith(@"USBSTOR\DISK", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (disks is not [var device] || Number(DiskPath(device.Id)) is not { } physical)
            throw new IOException("未在调试器下找到唯一的 USB 存储磁盘。");
        var volumes = new List<LyLinkOfflineVolume>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Removable) continue;
            var buf = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(drive.Name, buf, buf.Capacity)) continue;
            string path = buf.ToString();
            if (Number(path.TrimEnd('\\')) is { } n && n.Disk == physical.Disk)
                volumes.Add(new(serial, device.Id, n.Disk, n.Partition, drive.Name, path));
        }
        return Unique(serial, device.Id, physical.Disk, volumes);
    }

    [SupportedOSPlatform("windows")]
    internal void Write(ReadOnlySpan<byte> package)
    {
        if (Find(Serial) != this) throw new IOException("确认后调试器磁盘或挂载点发生变化，已阻止部署。");
        // Use a GUID path and a fresh name so reassigning the drive letter cannot redirect a copy.
        // Never replace or clean up files on a volume exposed by a probe.
        string path = Volume + Guid.NewGuid().ToString("N")[..8] + ".lylink";
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        var actual = new StringBuilder(256);
        if (GetFinalPathNameByHandleW(output.SafeFileHandle, actual, actual.Capacity, 1) is 0 or >= 256 ||
            !string.Equals(path, actual.ToString(), StringComparison.OrdinalIgnoreCase) || Find(Serial) != this)
            throw new IOException("打开的文件未能通过调试器卷核对，未传输工程内容。");
        output.Write(package);
        output.Flush(true);
    }
}
