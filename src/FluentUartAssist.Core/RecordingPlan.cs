using System.Runtime.InteropServices;

namespace FluentUartAssist.Core;

// A zero target is open-ended. Memory use is bounded independently of the duration.
public readonly record struct RecordingPlan(long Rate, int Channels, long Samples)
{
    public const long ReferenceDepth = 1L << 34;
    public const long Reserve = 256L << 20;
    public const int MaxSegments = 1_000_000;
    public const int Custom = -1, Reference = -2;
    private static readonly int[] Seconds = [259200, 86400, 43200, 18000, 7200, 3600, 3000, 1200, 600, 300, 120, 60];
    public static (int Seconds, string Label)[] Choices() =>
        [(0, "不限"), (Custom, "自定义…"), .. Seconds.Select(s => (s, Duration(s)))];

    public static string ReferenceDuration(long rate)
    {
        double seconds = ReferenceDepth / (double)rate;
        return seconds >= 3600 ? $"{seconds / 3600:0.00} h" : $"{seconds / 60:0.00} min";
    }
    public static string Duration(long seconds) => seconds % 3600 == 0 ? $"{seconds / 3600} h" :
        seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds} s";

    // Bound the time at risk if power fails, and the largest frame on the writer queue.
    public static int SegmentDepth(long rate) => (int)Math.Clamp(rate * 30 / LogicSeries.Step * LogicSeries.Step, 1 << 20, SampleTiming.MaxDepth);
    public int Depth => SegmentDepth(Rate);
    public long Segments => (Samples + Depth - 1) / Depth;

    // Stream cannot pause the USB producer. Size the backlog in seconds of input,
    // retaining the old minimum budget on memory-constrained machines. The channel
    // only holds references, so extra frames are allocated only when writes stall.
    internal int QueueCapacity(long memoryBudget)
    {
        int bytes = Depth / 8 * Channels;
        int limit = (int)(Math.Clamp(memoryBudget, 64L << 20, 384L << 20) / bytes);
        int tenSeconds = (int)((Rate * 10 + Depth - 1) / Depth);
        return Math.Clamp(Math.Max(tenSeconds, (64 << 20) / bytes), 1, Math.Min(limit, 32));
    }

    public long EstimatedBytes => checked((Samples + 7) / 8 * Channels +
        Segments * (Depth / LogicSeries.FineStep * sizeof(uint) + 16384));
    public double BytesPerSecond => Rate * (Channels / 8d + 4d / LogicSeries.FineStep + 16384d / Depth);
    public double AvailableSeconds(long free) => Math.Max(0, free - Reserve) / BytesPerSecond;

    public static string Size(long bytes) => bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):0.##} TiB" :
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.##} GiB" :
        bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.##} MiB" :
        bytes >= 1024 ? $"{bytes / 1024d:0.##} KiB" : $"{bytes} B";

    public void CheckSpace(long free, bool starting, int? frameSamples = null)
    {
        if (Samples < 0 || Segments > MaxSegments)
            throw new ArgumentException("总时长超出范围，请缩短时长或降低采样率。");
        long segment = ((frameSamples ?? Depth) + 63) / 64 * 8L * Channels + Depth / LogicSeries.FineStep * 4 + 16384;
        long needed = starting && Samples > 0 ? EstimatedBytes : segment;
        if (free < Reserve + needed)
            throw new IOException($"采集盘空间不足，剩余 {Size(free)}，需要 {Size(needed)}，另保留 {Size(Reserve)}。");
    }
}

public readonly record struct RecordingDisk(long Total, long Free)
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out long available, out long total, out long free);

    public static RecordingDisk Read(string folder)
    {
        var path = new DirectoryInfo(folder);
        while (!path.Exists) path = path.Parent ?? throw new IOException("采集盘不可用，请检查采集文件夹。");
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceEx(Path.EndsInDirectorySeparator(path.FullName) ? path.FullName : path.FullName + Path.DirectorySeparatorChar,
                out long available, out long total, out _)) throw new IOException("无法读取采集盘容量。");
            return new(total, available);
        }
        var drive = new DriveInfo(path.Root.FullName);
        return new(drive.TotalSize, drive.AvailableFreeSpace);
    }
}
