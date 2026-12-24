using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentUartAssist.Core;

public static class LogicDsl
{
    internal const int BlockSamples = 1 << 24;
    internal const int MaxBlocks = 8192;
    internal const long MaxExportBits = 64L * 1024 * 1024 * 1024 * 8;

    internal static int BlockCount(long count, int channels)
    {
        if (count <= 0 || channels is < 1 or > 64 || count > MaxExportBits / channels ||
            count > (long)MaxBlocks * BlockSamples)
            throw new InvalidDataException("单个 DSL 最多支持 64 GiB 原始数据、每通道 128 GiSa。请缩小时间范围后导出当前视窗或选区。");
        return (int)((count + BlockSamples - 1) / BlockSamples);
    }

    // Return the edge count so a dense recording can be shared with DSView even
    // when it would exceed the in-memory edge budget of our ordinary DSL reader.
    public static long Save(string path, LogicCapture capture, LogicViewport view, bool overwrite = false,
        IProgress<int>? progress = null, CancellationToken token = default) =>
        Export(path, capture, null, view, overwrite, progress, token);

    public static long Save(string path, LogicSeries series, LogicViewport view, bool overwrite = false,
        IProgress<int>? progress = null, CancellationToken token = default) =>
        Export(path, series.Timeline(), series, view, overwrite, progress, token);

    private static long Export(string path, LogicCapture capture, LogicSeries? series, LogicViewport view,
        bool overwrite, IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (view.Left < 0 || view.Right > capture.Count || view.Right <= view.Left)
            throw new ArgumentOutOfRangeException(nameof(view), "请选择有效的波形区间。");
        var channels = capture.Channels.OrderBy(c => c.Id).ToArray();
        if (channels.Length is < 1 or > 64 || channels.Any(c => c.Id is < 0 or >= 64) ||
            channels.DistinctBy(c => c.Id).Count() != channels.Length || capture.Rate is <= 0 or > 100_000_000_000)
            throw new InvalidDataException("波形通道或采样率无效。");
        int blocks = BlockCount(view.Width, channels.Length);
        path = Path.GetFullPath(path);
        if (!path.EndsWith(".dsl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请使用 .dsl 扩展名。");
        if (series != null)
        {
            string prefix = series.Path[..^LogicSeries.Extension.Length] + "-";
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(path[prefix.Length..^4], out _))
                throw new IOException("不能覆盖原始记录分段，请更换文件名。");
        }

        long? trigger = capture.TriggerSample - view.Left;
        if (trigger < 0 || trigger >= view.Width) trigger = null;
        long edges = 0;
        var previous = new ulong[channels.Length];
        progress?.Report(0);
        Write(path, overwrite, token, zip =>
        {
            Header(zip, capture.Rate, view.Width, view.Left, trigger, blocks, channels.Select(c => (c.Id, c.Name)));
            int percent = 0;
            for (int block = 0; block < blocks; block++)
            {
                token.ThrowIfCancellationRequested();
                long left = view.Left + (long)block * BlockSamples;
                var part = new LogicViewport(left, Math.Min(view.Right, left + BlockSamples));
                // A series timeline only holds channel IDs. Always read its original packed samples.
                var raw = series?.Window(part, token);
                for (int lane = 0; lane < channels.Length; lane++)
                {
                    token.ThrowIfCancellationRequested();
                    var channel = channels[lane];
                    var data = raw?.Data[lane] ?? Pack(channel, part, token);
                    if (block == 0) previous[lane] = (ulong)(data[0] & 1);
                    foreach (ulong word in MemoryMarshal.Cast<byte, ulong>(data))
                    {
                        edges += BitOperations.PopCount(word ^ (word << 1 | previous[lane]));
                        previous[lane] = word >> 63;
                    }
                    // Both sources zero-pad the final word. Ignore a transition into padding.
                    int last = (int)part.Width - 1;
                    if (part.Width % 64 != 0 && (data[last / 8] & (1 << (last % 8))) != 0) edges--;
                    using var output = zip.CreateEntry($"L-{channel.Id}/{block}", CompressionLevel.Fastest).Open();
                    output.Write(data);
                }
                int done = (int)((part.Right - view.Left) * 99 / view.Width);
                if (done != percent) progress?.Report(percent = done);
            }
        });
        progress?.Report(100);
        return edges;
    }

    // DSView stores each lane LSB first, padded to whole 64-bit words.
    private static byte[] Pack(LogicChannel channel, LogicViewport part, CancellationToken token)
    {
        var data = new byte[(part.Width + 63) / 64 * 8];
        int index = channel.After(part.Left);
        bool high = channel.Initial ^ ((index & 1) != 0);
        int start = 0;
        while (start < part.Width)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            long next = index < channel.Edges.Length ? Math.Min(part.Right, channel.Edges[index]) : part.Right;
            int end = (int)(next - part.Left);
            if (high)
            {
                int first = start / 8, last = (end - 1) / 8;
                byte head = (byte)(0xff << (start % 8));
                byte tail = (byte)(0xff >> (7 - (end - 1) % 8));
                if (first == last) data[first] |= (byte)(head & tail);
                else
                {
                    data[first] |= head;
                    data.AsSpan(first + 1, last - first - 1).Fill(0xff);
                    data[last] = tail;
                }
            }
            high = !high;
            index++;
            start = end;
        }
        return data;
    }

    internal static void Header(ZipArchive zip, long rate, long count, long first, long? trigger,
        int blocks, IEnumerable<(int Id, string Name)> probes)
    {
        var pins = probes.ToArray();
        using var output = zip.CreateEntry("header").Open();
        using var writer = new StreamWriter(output, new UTF8Encoding(false)) { NewLine = "\n" };
        // The DSView session driver applies the version when it encounters capturefile.
        writer.WriteLine("[version]\nversion = 3\n[header]\ndriver = virtual-session\ndevice mode = 0\ncapturefile = data");
        writer.WriteLine($"total samples = {count}\ntotal probes = {pins.Length}\ntotal blocks = {blocks}");
        writer.WriteLine($"samplerate = {rate} Hz\nfirst sample = {first}\ntrigger pos = {trigger ?? 0}");
        if (trigger != null) writer.WriteLine($"bench trigger = {trigger}");
        foreach (var (id, name) in pins)
        {
            string label = string.IsNullOrWhiteSpace(name) ? id.ToString() : name.ReplaceLineEndings(" ").Replace('\0', ' ');
            writer.WriteLine($"probe{id} = {label}");
        }
    }

    internal static void Write(string path, bool overwrite, CancellationToken token, Action<ZipArchive> write)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                write(zip);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }
}
