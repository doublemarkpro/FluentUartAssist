using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace FluentUartAssist.Core;

public enum LogicCondition { Ignore, Rising, Falling, High, Low }
public sealed record LogicPin(int Id, LogicCondition Condition = LogicCondition.Ignore);
public sealed record LogicSampling(long Rate, int Depth, LogicPin[] Pins, int Position = 25, int Repeat = 1,
    bool Any = false, double Threshold = 1.0)
{
    public static readonly long[] Rates = [50_000, 100_000, 200_000, 500_000, 1_000_000, 2_000_000, 5_000_000, 10_000_000, 20_000_000, 25_000_000, 50_000_000, 100_000_000];
    public bool Triggered => Pins.Any(p => p.Condition != LogicCondition.Ignore);
    public long? RecordingSamples { get; init; }
    public RecordingPlan? Recording => RecordingSamples is long samples ? new(Rate, Pins.Length, samples) : null;
    public int Width => Pins.Length * sizeof(ulong);
    public int Pre => Triggered ? (int)((long)Depth * Position / 100) : 0;

    public void Validate()
    {
        if (!Rates.Contains(Rate) || Depth is < 1024 or > SampleTiming.MaxDepth ||
            Position is < 0 or > 99 || Repeat is < 0 or > 10000 || !(Threshold >= 0.1 && Threshold <= 3.3))
            throw new ArgumentException("请检查采样率、深度、阈值、触发位置和重复次数。");
        if (Pins.Length is < 1 or > 16 || !Pins.Select(p => p.Id).SequenceEqual(Pins.Select(p => p.Id).Distinct().Order()) ||
            Pins.Any(p => p.Id is < 0 or > 15 || !Enum.IsDefined(p.Condition)))
            throw new ArgumentException("请选择 1–16 条有效通道。");
        int max = SampleProfile.Options.First(p => Rate <= p.Maximum).Channels;
        if (Pins.Length > max) throw new ArgumentException($"当前速率最多开启 {max} 条通道，请减少通道或降低采样率。");
        if (Recording is { } plan && (Repeat != 0 || Triggered || Depth != plan.Depth ||
            plan.Samples < 0 || plan.Samples > (long)Depth * RecordingPlan.MaxSegments))
            throw new ArgumentException("长时记录参数无效，请核对时长、采样率和模式。");
    }
}

// Each row on the wire contains 64 chronological samples per enabled channel, LSB first.
public sealed record LogicWindow(long Rate, int[] Pins, byte[][] Data, int Count, long First, int? Trigger)
{
    public LogicCapture Wave(int budget = LogicCapture.EdgeLimit)
    {
        var channels = new List<LogicChannel>();
        for (int i = 0; i < Pins.Length; i++)
        {
            var bytes = Data[i];
            var edges = new List<long>();
            ulong previous = (ulong)(bytes[0] & 1);
            for (int j = 0; j * 8 < Count; j += 8)
            {
                ulong word = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(j));
                ulong flips = word ^ (word << 1 | previous);
                previous = word >> 63;
                while (flips != 0)
                {
                    int sample = j * 8 + BitOperations.TrailingZeroCount(flips);
                    if (sample >= Count) break;
                    if (--budget < 0) throw new InvalidDataException("跳变过多，请缩短采集深度或减少通道。");
                    edges.Add(sample);
                    flips &= flips - 1;
                }
            }
            channels.Add(new(Pins[i], "", (bytes[0] & 1) != 0, edges.ToArray()));
        }
        return new(Rate, Count, channels.ToArray(), []);
    }

    public void Save(string file, bool overwrite = false) => SaveFile(file, null, overwrite);

    internal void SaveFile(string file, uint[]? levels, bool overwrite = false)
    {
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var header = new StringBuilder("[version]\nversion = 3\n[header]\ndevice mode = 0\ntotal blocks = 1\n");
                header.AppendLine($"total probes = {Pins.Length}\ntotal samples = {Count}\nsamplerate = {Rate} Hz");
                header.AppendLine($"first sample = {First}");
                if (Trigger is int t) header.AppendLine($"trigger pos = {t}\nbench trigger = {t}");
                for (int i = 0; i < Pins.Length; i++)
                {
                    header.AppendLine($"probe{Pins[i]} = {Pins[i]}");
                    using var block = zip.CreateEntry($"L-{Pins[i]}/0", CompressionLevel.NoCompression).Open();
                    block.Write(Data[i]);
                }
                if (levels != null)
                {
                    using var summary = zip.CreateEntry("bench-levels", CompressionLevel.NoCompression).Open();
                    summary.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(levels.AsSpan()));
                }
                using var meta = zip.CreateEntry("header").Open();
                meta.Write(Encoding.UTF8.GetBytes(header.ToString()));
            }
            File.Move(temp, file, overwrite);
        }
        finally { File.Delete(temp); }
    }
}

public sealed partial class LogicSampler
{
    private readonly LogicSampling _settings;
    private readonly int[] _pins;
    private readonly ulong[][] _ring;
    private readonly byte[] _carry;
    private int _pending;
    private long _eligible, _target = -1;
    private int? _trigger;
    private readonly int _rows;
    public long Received { get; private set; }
    public int Completed { get; private set; }
    internal LogicHistory? History { get; init; }
    internal bool LimitReached => _rolling && History is { NearLimit: true };
    private readonly bool _rolling;
    public bool Done => LimitReached || _settings.Repeat > 0 && Completed >= _settings.Repeat ||
        _settings.RecordingSamples is > 0 && Received >= _settings.RecordingSamples;
    public bool Waiting => _settings.Triggered && _target < 0;
    public bool PartialPacket => _pending != 0;

    public LogicSampler(LogicSampling settings, bool rolling = false)
    {
        settings.Validate();
        _settings = settings;
        _rolling = rolling;
        _pins = settings.Pins.Select(p => p.Id).ToArray();
        _rows = Math.Max((settings.Depth + 63) / 64, StripWidth / 2) + 2;
        _ring = _pins.Select(_ => new ulong[_rows]).ToArray();
        _carry = new byte[settings.Width];
        _eligible = Math.Max(1, settings.Pre);
        if (rolling && (settings.Triggered || settings.Repeat != 0))
            throw new ArgumentException("滚动预览不能同时设置触发或重复次数。");
        if (!settings.Triggered && !rolling) _target = NextEnd(0);
    }

    private long NextEnd(long start) => _settings.RecordingSamples is > 0 and long limit
        ? Math.Min(limit, start + _settings.Depth) : start + _settings.Depth;

    public void TriggerNow()
    {
        if (!Waiting) return;
        int before = (int)Math.Min(Received, _settings.Pre);
        _target = Received + _settings.Depth - before;
        _trigger = before;
    }

    public void Feed(ReadOnlySpan<byte> buffer, Action<LogicWindow> publish)
    {
        if (Done) return;
        int width = _carry.Length;
        if (_pending != 0)
        {
            int n = Math.Min(width - _pending, buffer.Length);
            buffer[..n].CopyTo(_carry.AsSpan(_pending));
            buffer = buffer[n..];
            _pending += n;
            if (_pending < width) return;
            _pending = 0;
            Push(_carry, publish);
        }
        while (!Done && buffer.Length >= width)
        {
            Push(buffer[..width], publish);
            buffer = buffer[width..];
        }
        if (!Done && !buffer.IsEmpty)
        {
            buffer.CopyTo(_carry);
            _pending = buffer.Length;
        }
    }

    private void Push(ReadOnlySpan<byte> input, Action<LogicWindow> publish)
    {
        int row = (int)(Received / 64 % _rows), prev = row == 0 ? _rows - 1 : row - 1;
        bool scan = Waiting && _eligible < Received + 64;
        uint levels = 0;
        ulong match = _settings.Any ? 0 : ulong.MaxValue;
        for (int i = 0; i < _pins.Length; i++)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(input[(i * 8)..]);
            var lane = _ring[i];
            lane[row] = word;
            History?.Append(i, Received, word, lane[prev] >> 63);
            if (word != 0) levels |= 1u << i;
            if (word != ulong.MaxValue) levels |= 1u << (i + 16);
            if (!scan || _settings.Pins[i].Condition == LogicCondition.Ignore) continue;
            ulong prior = word << 1 | lane[prev] >> 63;
            ulong hit = _settings.Pins[i].Condition switch
            {
                LogicCondition.Rising => word & ~prior,
                LogicCondition.Falling => prior & ~word,
                LogicCondition.High => word,
                _ => ~word
            };
            match = _settings.Any ? match | hit : match & hit;
        }
        if (scan)
        {
            if (_eligible > Received) match &= ulong.MaxValue << (int)(_eligible - Received);
            if (match != 0)
            {
                _trigger = _settings.Pre;
                _target = Received + BitOperations.TrailingZeroCount(match) + _settings.Depth - _settings.Pre;
            }
        }
        AppendLevels(levels);
        Received += 64;
        if (_target < 0 || Received < _target) return;
        if (_settings.RecordingSamples is > 0 and long limit && Received > limit) Received = limit;
        int length = _settings.RecordingSamples.HasValue ? checked((int)(_target - _lastEnd)) : _settings.Depth;
        var frame = Slice(_target - length, length, _trigger);
        _lastEnd = _target;
        _lastTrigger = CurrentTrigger;
        Completed++;
        _eligible = _target + _settings.Pre;
        _target = _settings.Triggered ? -1 : NextEnd(_target);
        _trigger = null;
        publish(frame);
    }

    private long _lastEnd;
    private long? _lastTrigger;
    private long? CurrentTrigger => _trigger.HasValue ? _target - _settings.Depth + _trigger : null;

    internal LogicCapture? Freeze() => Received > 0 && History is { Overflow: false } history
        ? history.Finish(_settings, Received, CurrentTrigger ?? _lastTrigger)
        : null;

    public LogicWindow? Tail(int max, bool partialOnly = false)
    {
        long start = partialOnly ? _lastEnd : 0;
        int count = (int)Math.Min(Received - start, Math.Min(max, _settings.Depth));
        long? offset = CurrentTrigger - (Received - count);
        return count <= 0 ? null : Slice(Received - count, count, offset >= 0 && offset < count ? (int?)offset : null);
    }

    private LogicWindow Slice(long first, int count, int? trigger)
    {
        var data = new byte[_pins.Length][];
        int offset = (int)(first % 64);
        for (int i = 0; i < _pins.Length; i++)
        {
            var lane = _ring[i];
            var outBytes = data[i] = new byte[((count + 63) / 64) * 8];
            int p = (int)(first / 64 % _rows);
            for (int j = 0; j < outBytes.Length; j += 8)
            {
                ulong v = lane[p] >> offset;
                if (++p == _rows) p = 0;
                if (offset != 0) v |= lane[p] << (64 - offset);
                if (j + 8 == outBytes.Length && count % 64 != 0) v &= (1UL << (count % 64)) - 1;
                BinaryPrimitives.WriteUInt64LittleEndian(outBytes.AsSpan(j), v);
            }
        }
        return new(_settings.Rate, _pins, data, count, first, trigger);
    }
}
