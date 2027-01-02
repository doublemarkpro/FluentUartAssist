using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace FluentUartAssist.Core;

public sealed record LyLinkWatchVariable(LyLinkSymbol Symbol, ValueTypeCode Type)
{
    public static ValueTypeCode[] Types(int size) => size switch
    {
        1 => [ValueTypeCode.UInt8, ValueTypeCode.Int8, ValueTypeCode.Bool],
        2 => [ValueTypeCode.UInt16, ValueTypeCode.Int16],
        4 => [ValueTypeCode.UInt32, ValueTypeCode.Int32, ValueTypeCode.Float32],
        8 => [ValueTypeCode.UInt64, ValueTypeCode.Int64, ValueTypeCode.Float64],
        _ => []
    };

    public LyLinkWatchPoint Decode(int channel, ReadOnlySpan<byte> data, double time, bool gap)
    {
        if (data.Length != Symbol.Size || !Types(Symbol.Size).Contains(Type))
            throw new InvalidDataException($"变量 {Symbol.Name} 的类型与长度不匹配。");
        // Avoid converting 64-bit integers through double for the value table and Text CSV column.
        object raw = Type switch
        {
            ValueTypeCode.Bool => data[0] != 0,
            ValueTypeCode.UInt8 => data[0],
            ValueTypeCode.Int8 => unchecked((sbyte)data[0]),
            ValueTypeCode.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(data),
            ValueTypeCode.Int16 => BinaryPrimitives.ReadInt16LittleEndian(data),
            ValueTypeCode.Int32 => BinaryPrimitives.ReadInt32LittleEndian(data),
            ValueTypeCode.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(data),
            ValueTypeCode.Int64 => BinaryPrimitives.ReadInt64LittleEndian(data),
            ValueTypeCode.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(data),
            ValueTypeCode.Float32 => BinaryPrimitives.ReadSingleLittleEndian(data),
            ValueTypeCode.Float64 => BinaryPrimitives.ReadDoubleLittleEndian(data),
            _ => throw new InvalidDataException("当前类型不支持追踪。")
        };
        double value = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
        string text = Convert.ToString(raw, CultureInfo.InvariantCulture)!;
        return new(time, channel, Symbol.Name, Type.ToString(), Symbol.Address, text,
            Convert.ToHexString(data), value, gap || !double.IsFinite(value));
    }
}

/// <summary>One verified image, one identified target and one fixed watch list per attachment.
/// Runs on a single worker. The owner of the transport closes WinUSB after this reader detaches.</summary>
public sealed class LyLinkWatchReader : IDisposable
{
    private readonly LyLinkTargetInfo _target;
    private readonly LyLinkElf _elf;
    private readonly LyLinkWatchVariable[] _variables;
    private readonly LyLinkSwd _swd;
    private readonly List<SpanGroup> _groups = [];
    private sealed record SpanGroup(uint Start, byte[] Buffer, int[] Channels);
    private bool _ready;
    private bool _knownRamOnly;

    public static LyLinkWatchReader ReadKnownRam(LyLinkTargetInfo target, LyLinkWatchVariable[] variables,
        Func<byte[], byte[]> exchange, int packetSize)
    {
        if (!target.HasRamMap || variables.Any(v => !target.ContainsRam(v.Symbol.Address, v.Symbol.Size) ||
            v.Symbol.Section != "SRAM" || v.Symbol.Size is not (1 or 2 or 4 or 8) ||
            v.Symbol.Address % Math.Min(4, v.Symbol.Size) != 0))
            throw new InvalidDataException("手动观察地址未对齐或超出开发板报告的内存范围。");
        return new(target, new(variables.Select(v => v.Symbol).ToArray(), []), variables, exchange, packetSize)
        { _knownRamOnly = true };
    }
    private double? _lastTime;

    public LyLinkWatchReader(LyLinkTargetInfo target, LyLinkElf elf, LyLinkWatchVariable[] variables,
        Func<byte[], byte[]> exchange, int packetSize)
    {
        _target = target;
        _elf = elf;
        _variables = [.. variables];
        _swd = new(exchange, packetSize);
    }

    private void Validate()
    {
        if (_variables.Length is < 1 or > 8 || _variables.Select(v => v.Symbol.Address).Distinct().Count() != _variables.Length)
            throw new InvalidDataException("请选择 1 至 8 个不同地址的变量。");
        foreach (var v in _variables)
        {
            if (!_elf.Symbols.Contains(v.Symbol) || !LyLinkWatchVariable.Types(v.Symbol.Size).Contains(v.Type) ||
                !_target.ContainsRam(v.Symbol.Address, v.Symbol.Size))
                throw new InvalidDataException($"变量 {v.Symbol.Name} 与 ELF 类型或目标 SRAM 范围不符。");
        }
        // Restrict image comparisons to the normal embedded flash aperture. Never follow arbitrary
        // addresses in the input file into peripherals, system ROM, external buses or option bytes.
        ulong total = 0;
        foreach (var segment in _elf.FlashSegments)
        {
            if (segment.Address < 0x08000000 || segment.Data.Length == 0 ||
                (ulong)segment.Address + (ulong)segment.Data.Length > 0x08200000)
                throw new InvalidDataException("当前支持位于 0x08000000 至 0x081FFFFF 的片内 Flash 加载段。");
            total += (uint)segment.Data.Length;
        }
        if (!_knownRamOnly && total is < 16 or > 0x200000)
            throw new InvalidDataException("没有足够的可核对 Flash 内容，请使用与目标程序匹配的完整 ELF。");

        _groups.Clear();
        var ordered = Enumerable.Range(0, _variables.Length).OrderBy(i => _variables[i].Symbol.Address).ToArray();
        for (int i = 0; i < ordered.Length;)
        {
            uint start = _variables[ordered[i]].Symbol.Address & ~3u, end = start;
            int first = i;
            while (i < ordered.Length)
            {
                var symbol = _variables[ordered[i]].Symbol;
                if ((symbol.Address & ~3u) > end) break;
                end = Math.Max(end, (symbol.Address + (uint)symbol.Size + 3u) & ~3u);
                i++;
            }
            int size = (int)(end - start);
            if (!_target.ContainsRam(start, size)) throw new InvalidDataException("对齐后的读取超出目标 SRAM。");
            _groups.Add(new(start, new byte[size], ordered[first..i]));
        }
    }

    public void Verify(int frequency, CancellationToken token, Action<int>? progress = null)
    {
        _ready = false;
        token.ThrowIfCancellationRequested();
        Validate();
        _swd.Attach(_target, frequency, token);
        int total = _elf.FlashSegments.Sum(s => s.Data.Length), done = 0, previous = -1;
        var buffer = new byte[1024];
        foreach (var segment in _elf.FlashSegments)
        {
            int offset = 0;
            while (offset < segment.Data.Length)
            {
                uint current = segment.Address + (uint)offset;
                int prefix = (int)(current & 3);
                int n = Math.Min(segment.Data.Length - offset, buffer.Length - prefix);
                _swd.ReadWords(current & ~3u, buffer.AsSpan(0, (prefix + n + 3) & ~3), token);
                if (!buffer.AsSpan(prefix, n).SequenceEqual(segment.Data.AsSpan(offset, n)))
                    throw new InvalidDataException("板上固件与 ELF 加载段不一致，已停止。请选择烧录时同一次构建的文件。");
                offset += n;
                done += n;
                int percent = (int)(100L * done / total);
                if (previous != percent) { progress?.Invoke(percent); previous = percent; }
            }
        }
        token.ThrowIfCancellationRequested();
        if (_knownRamOnly) progress?.Invoke(100);
        _ready = true;
    }

    public LyLinkWatchPoint[] Poll(Stopwatch clock, int periodMs, CancellationToken token)
    {
        if (!_ready) throw new InvalidOperationException("请先完成目标与固件核对。");
        var result = new LyLinkWatchPoint[_variables.Length];
        int k = 0;
        double begin = clock.Elapsed.TotalSeconds;
        bool gap = _lastTime.HasValue && begin - _lastTime.Value > periodMs * .0025;
        _lastTime = begin;
        try
        {
            foreach (var group in _groups)
            {
                double t0 = clock.Elapsed.TotalSeconds;
                _swd.ReadWords(group.Start, group.Buffer, token);
                double time = (t0 + clock.Elapsed.TotalSeconds) / 2;
                foreach (int channel in group.Channels)
                {
                    var binding = _variables[channel];
                    var bytes = group.Buffer.AsSpan((int)(binding.Symbol.Address - group.Start), binding.Symbol.Size);
                    result[k++] = binding.Decode(channel, bytes, time, gap);
                }
            }
            return result;
        }
        catch { _ready = false; throw; }
    }

    public void Dispose()
    {
        _ready = false;
        _swd.Dispose();
    }
}
