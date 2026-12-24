using System.IO.Compression;
using System.Runtime.InteropServices;

namespace FluentUartAssist.Core;

// The index never contains paths. Segment i is always a sibling numbered DSL.
// Each committed row stores the sample count, file size and two level bits per lane per Step.
// Short pulses therefore survive zooming out without expanding every edge into a long.
public sealed partial class LogicSeries : IDisposable
{
    public const string Extension = ".fbseries";
    internal const int FineStep = 2048, Step = 64 * FineStep;
    private const ulong Magic = 0x3153454952455346; // FSERIES1
    private const int Header = 32;
    private readonly FileStream _index;
    private readonly int _depth, _rowSize;
    private readonly int[] _pins, _sizes;
    private readonly uint[] _overview;
    private readonly uint _levels;
    public long Rate { get; }
    public long Count { get; }
    public int Segments => _sizes.Length;
    public long StorageBytes { get; }
    public string Path => _index.Name;
    public long Target { get; }
    public bool Incomplete => Target > Count || (_index.Length - Header) % _rowSize != 0;
    public void Dispose() => _index.Dispose();

    internal static FileStream Create(string path, LogicSampling settings)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            w.Write(Magic);
            w.Write(settings.Rate);
            w.Write(settings.Depth);
            w.Write(settings.Pins.Sum(p => 1 << p.Id));
            w.Write(settings.RecordingSamples!.Value);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static uint Levels(ulong word, ulong mask, int lane) =>
        (word != 0 ? 1u << lane : 0) | (word != mask ? 1u << (lane + 16) : 0);

    internal static long Append(FileStream index, string file, LogicWindow frame, int depth)
    {
        var fine = new uint[(frame.Count + FineStep - 1) / FineStep];
        var row = new uint[depth / Step + 2];
        for (int lane = 0; lane < frame.Pins.Length; lane++)
        {
            var words = MemoryMarshal.Cast<byte, ulong>(frame.Data[lane]);
            for (int i = 0; i < words.Length; i++)
            {
                int remaining = frame.Count - i * 64;
                ulong mask = remaining >= 64 ? ulong.MaxValue : (1UL << remaining) - 1;
                fine[i * 64 / FineStep] |= Levels(words[i] & mask, mask, lane);
            }
        }
        for (int i = 0; i < fine.Length; i++) row[2 + i / (Step / FineStep)] |= fine[i];
        frame.SaveFile(file, fine);
        row[0] = (uint)frame.Count;
        row[1] = checked((uint)new FileInfo(file).Length);
        index.Write(MemoryMarshal.AsBytes(row.AsSpan()));
        index.Flush();
        return row[1];
    }

    public static LogicSeries Open(string file, CancellationToken token = default)
    {
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { return new(stream, token); }
        catch { stream.Dispose(); throw; }
    }

    private LogicSeries(FileStream stream, CancellationToken token)
    {
        _index = stream;
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
        if (reader.ReadUInt64() != Magic) throw new InvalidDataException("长时记录索引版本无效。");
        Rate = reader.ReadInt64();
        _depth = reader.ReadInt32();
        int mask = reader.ReadInt32();
        Target = reader.ReadInt64();
        if (!LogicSampling.Rates.Contains(Rate) || _depth is < 1048576 or > SampleTiming.MaxDepth ||
            _depth % Step != 0 || mask is <= 0 or > 65535 || Target < 0 || Target > (long)_depth * RecordingPlan.MaxSegments)
            throw new InvalidDataException("长时记录参数无效。");
        _pins = Enumerable.Range(0, 16).Where(i => (mask & (1 << i)) != 0).ToArray();
        _rowSize = (_depth / Step + 2) * 4;
        long n = (stream.Length - Header) / _rowSize;
        if (n is < 1 or > RecordingPlan.MaxSegments) throw new InvalidDataException("未找到有效的已保存分段。");
        _sizes = new int[n];
        _overview = new uint[n];
        var row = new uint[_rowSize / 4];
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(MemoryMarshal.AsBytes(row.AsSpan()));
            if (row[0] == 0 || row[0] > _depth || i < n - 1 && row[0] != _depth || row[1] is 0 or > 80_000_000)
                throw new InvalidDataException($"第 {i + 1} 段索引无效。");
            Count += row[0];
            _sizes[i] = (int)row[1];
            for (int j = 2; j < row.Length; j++) _overview[i] |= row[j];
            _levels |= _overview[i];
        }
        if (Target > 0 && Count > Target) throw new InvalidDataException("长时记录长度超出计划。");
        StorageBytes = stream.Length + _sizes.Sum(bytes => (long)bytes);
        var journal = new FileInfo(System.IO.Path.ChangeExtension(Path, ".txt"));
        if (journal.Exists && !journal.Attributes.HasFlag(FileAttributes.ReparsePoint)) StorageBytes += journal.Length;
    }

    private string SegmentPath(int i)
    {
        string file = Path[..^Extension.Length] + $"-{i + 1:D5}.dsl";
        var info = new FileInfo(file);
        if (!info.Exists || info.Length != _sizes[i] || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"第 {i + 1} 段缺失或已变更，请检查 {info.Name}。");
        return file;
    }

    private ZipArchive Segment(int i) => ZipFile.OpenRead(SegmentPath(i));

    // Read only referenced entries. A deflated entry need not support Seek.
    private static void Read(ZipArchive zip, string name, int bytes, int offset, Span<byte> result, CancellationToken token)
    {
        var entry = zip.GetEntry(name);
        if (entry == null || entry.Length != bytes) throw new InvalidDataException($"记录数据块 {name} 长度异常。");
        using var input = entry.Open();
        if (input.CanSeek)
        {
            input.Seek(offset, SeekOrigin.Begin);
            offset = 0;
        }
        Span<byte> skip = stackalloc byte[8192];
        while (offset > 0)
        {
            token.ThrowIfCancellationRequested();
            int chunk = Math.Min(offset, skip.Length);
            input.ReadExactly(skip[..chunk]);
            offset -= chunk;
        }
        input.ReadExactly(result);
    }

    private void Check(LogicViewport view)
    {
        if (view.Left < 0 || view.Right > Count || view.Width <= 0) throw new ArgumentOutOfRangeException(nameof(view));
    }

    public LogicWindow Window(LogicViewport view, CancellationToken token = default)
    {
        Check(view);
        if (view.Width > SampleTiming.MaxDepth) throw new ArgumentException("请先放大到 32 MiSa 以内。");
        int length = (int)view.Width;
        int bytes = ((length + 63) / 64) * 8;
        var data = _pins.Select(_ => new byte[bytes]).ToArray();
        var buffer = new byte[bytes + 8];
        int shift = (int)(view.Left % 64);
        long first = view.Left - shift;
        for (int i = (int)(first / _depth); i * (long)_depth < view.Right; i++)
        {
            long start = (long)i * _depth;
            int size = (int)Math.Min(_depth, Count - start);
            int from = (int)Math.Max(0, first - start);
            int to = ((int)Math.Min(size, view.Right - start) + 63) / 64 * 64;
            using var zip = Segment(i);
            for (int lane = 0; lane < _pins.Length; lane++)
            {
                token.ThrowIfCancellationRequested();
                Read(zip, $"L-{_pins[lane]}/0", (size + 63) / 64 * 8, from / 8, buffer.AsSpan(0, (to - from) / 8), token);
                var words = MemoryMarshal.Cast<byte, ulong>(buffer.AsSpan(0, (to - from) / 8));
                var target = MemoryMarshal.Cast<byte, ulong>(data[lane].AsSpan());
                for (int k = 0, j = (int)((start + from - first) / 64); k < words.Length; k++, j++)
                {
                    if (j < target.Length) target[j] |= words[k] >> shift;
                    if (shift > 0 && j > 0) target[j - 1] |= words[k] << (64 - shift);
                }
                if (length % 64 != 0) target[^1] &= (1UL << (length % 64)) - 1;
            }
        }
        return new(Rate, _pins, data, length, view.Left, null);
    }

    public LiveStrip View(LogicViewport view, CancellationToken token = default)
    {
        Check(view);
        long stride = 1;
        while (stride * 4096 < view.Width) stride *= 2;
        var columns = new uint[(view.Width + stride - 1) / stride];
        if (stride < FineStep)
        {
            var window = Window(view, token);
            for (int lane = 0; lane < _pins.Length; lane++)
            {
                token.ThrowIfCancellationRequested();
                var words = MemoryMarshal.Cast<byte, ulong>(window.Data[lane]);
                int step = (int)Math.Min(stride, 64);
                for (int sample = 0; sample < window.Count; sample += step)
                {
                    ulong mask = ulong.MaxValue >> (64 - Math.Min(step, window.Count - sample));
                    ulong word = (words[sample / 64] >> (sample % 64)) & mask;
                    columns[sample / stride] |= Levels(word, mask, lane);
                }
            }
        }
        else
        {
            int unit = stride >= _depth ? _depth : stride >= Step ? Step : FineStep;
            var row = new uint[_depth / unit];
            for (int i = (int)(view.Left / _depth); (long)i * _depth < view.Right; i++)
            {
                token.ThrowIfCancellationRequested();
                long start = (long)i * _depth;
                int used = (int)((Math.Min(_depth, Count - start) + unit - 1) / unit);
                if (unit == _depth) row[0] = _overview[i];
                else if (unit == Step)
                {
                    var bytes = MemoryMarshal.AsBytes(row.AsSpan());
                    long offset = Header + (long)i * _rowSize + 8;
                    while (!bytes.IsEmpty)
                    {
                        int n = RandomAccess.Read(_index.SafeFileHandle, bytes, offset);
                        if (n == 0) throw new EndOfStreamException();
                        offset += n;
                        bytes = bytes[n..];
                    }
                }
                else
                {
                    using var zip = Segment(i);
                    Read(zip, "bench-levels", used * 4, 0, MemoryMarshal.AsBytes(row.AsSpan(0, used)), token);
                }
                for (int j = 0; j < used; j++)
                {
                    long at = start + (long)j * unit;
                    if (at >= view.Right || at + unit <= view.Left) continue;
                    columns[Math.Max(0, at - view.Left) / stride] |= row[j];
                    columns[(Math.Min(view.Right, at + unit) - 1 - view.Left) / stride] |= row[j];
                }
            }
        }
        return new(Rate, _pins, view.Left, view.Right, stride, columns) { FullHistory = true };
    }
}
