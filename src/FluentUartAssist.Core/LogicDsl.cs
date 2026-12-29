using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentUartAssist.Core;

// Reuse a measured compression ratio only for the same inputs. Never use it
// for disk admission, which must cover the uncompressed recording.
public sealed record DslSizeReference(long Rate, int PinMask, long Samples, long Bytes)
{
    public long? Predict(RecordingPlan plan, int mask)
    {
        if (plan.Rate != Rate || mask != PinMask || Samples <= 0 || Bytes <= 0 ||
            !LogicDsl.CanExport(plan.Samples, plan.Channels)) return null;
        double estimate = Bytes * (double)plan.Samples / Samples;
        return estimate >= 1 && estimate < (1L << 37) ? (long)Math.Round(estimate) : null;
    }
}

public static class LogicDsl
{
    internal const int BlockSamples = 1 << 24;
    internal const int MaxBlocks = 8192;
    internal const long MaxExportBits = 64L * 1024 * 1024 * 1024 * 8;
    private const CompressionLevel LaneCompression = CompressionLevel.Fastest;

    // Sample up to three evenly spaced DSL blocks, including quiet and active
    // lanes. Keep the temporary compressed buffer bounded to one lane.
    public static long EstimateBytes(LogicSeries series, CancellationToken token = default)
    {
        var capture = series.Timeline();
        int blocks = BlockCount(series.Count, capture.Channels.Length);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            Header(zip, series.Rate, series.Count, 0, null, blocks, capture.Channels.Select(c => (c.Id, c.Name)));
        long header = buffer.Length, payload = 0, samples = 0;
        int take = Math.Min(3, blocks);
        for (int i = 0; i < take; i++)
        {
            int block = (2 * i + 1) * blocks / (2 * take);
            long left = (long)block * BlockSamples;
            var part = series.Window(new(left, Math.Min(series.Count, left + BlockSamples)), token);
            samples += part.Count;
            foreach (var lane in part.Data)
            {
                token.ThrowIfCancellationRequested();
                buffer.SetLength(0);
                using (var deflate = new DeflateStream(buffer, LaneCompression, true)) deflate.Write(lane);
                payload += buffer.Length;
            }
        }
        // Local ZIP header plus central directory, including the two entry names.
        return header + (long)Math.Round(payload * (double)series.Count / samples) + 88L * blocks * capture.Channels.Length;
    }

    public static bool CanExport(long count, int channels) =>
        count > 0 && channels is >= 1 and <= 64 && count <= MaxExportBits / channels &&
        count <= (long)MaxBlocks * BlockSamples;

    internal static int BlockCount(long count, int channels)
    {
        if (!CanExport(count, channels))
            throw new InvalidDataException("单个 DSL 最多支持 64 GiB 原始数据、每通道 128 GiSa。请缩小时间范围后导出当前视窗或选区。");
        return (int)((count + BlockSamples - 1) / BlockSamples);
    }

    // Return the edge count so a dense recording can be shared with DSView even
    // when it would exceed the in-memory edge budget of our ordinary DSL reader.
    public static long Save(string path, LogicCapture capture, LogicViewport view, bool overwrite = false,
        IProgress<int>? progress = null, CancellationToken token = default, IReadOnlyDictionary<int, string>? aliases = null) =>
        Export(path, capture, null, view, overwrite, progress, token, aliases);

    public static long Save(string path, LogicSeries series, LogicViewport view, bool overwrite = false,
        IProgress<int>? progress = null, CancellationToken token = default, IReadOnlyDictionary<int, string>? aliases = null) =>
        Export(path, series.Timeline(), series, view, overwrite, progress, token, aliases);

    private static long Export(string path, LogicCapture capture, LogicSeries? series, LogicViewport view,
        bool overwrite, IProgress<int>? progress, CancellationToken token, IReadOnlyDictionary<int, string>? aliases)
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
            Header(zip, capture.Rate, view.Width, view.Left, trigger, blocks, channels.Select(c =>
                (c.Id, aliases != null && aliases.TryGetValue(c.Id, out var name) && !string.IsNullOrWhiteSpace(name)
                    ? name : c.Name)));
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
                    using var output = zip.CreateEntry($"L-{channel.Id}/{block}", LaneCompression).Open();
                    output.Write(data);
                }
                int done = (int)((part.Right - view.Left) * 99 / view.Width);
                if (done != percent) progress?.Report(percent = done);
            }
        });
        progress?.Report(100);
        return edges;
    }

    // The caller holds the exported file open through the source switch and cleanup.
    // Compare what the ordinary DSL reader actually reconstructed to every source bit.
    public static LogicCapture VerifyFullExport(FileStream file, LogicSeries series,
        IProgress<int>? progress = null, CancellationToken token = default)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, true);
        var capture = LogicCapture.Read(zip, token, progress == null ? null : new ReadProgress(progress));
        if (capture.Rate != series.Rate || capture.Count != series.Count ||
            !capture.Channels.Select(c => c.Id).SequenceEqual(series.Timeline().Channels.Select(c => c.Id)))
            throw new InvalidDataException("DSL 采样参数与原始记录不一致。");
        int percent = 50;
        for (long left = 0; left < series.Count; left += BlockSamples)
        {
            var view = new LogicViewport(left, Math.Min(left + BlockSamples, series.Count));
            var original = series.Window(view, token);
            for (int lane = 0; lane < original.Pins.Length; lane++)
            {
                token.ThrowIfCancellationRequested();
                if (!original.Data[lane].AsSpan().SequenceEqual(Pack(capture.Channels[lane], view, token)))
                    throw new InvalidDataException($"DSL 的 CH{original.Pins[lane]} 数据与原始记录不一致。");
            }
            int done = 50 + (int)(50 * view.Right / series.Count);
            if (done > percent) progress?.Report(percent = done);
        }
        return capture;
    }

    private sealed class ReadProgress(IProgress<int> progress) : IProgress<int>
    {
        public void Report(int value) => progress.Report(value / 2);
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
            // DSView reads these values as GLib key-file strings, including backslash escapes.
            writer.WriteLine($"probe{id} = {label.Replace("\\", "\\\\")}");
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
