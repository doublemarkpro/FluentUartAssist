using System.Numerics;
using System.Runtime.InteropServices;

namespace FluentUartAssist.Core;

// All positions, including loaded edges, stay in the recording's sample coordinates.
public sealed record SeriesPage(LogicViewport Range, LogicCapture? Detail, LiveStrip? Summary)
{
    public bool Covers(LogicViewport view) => Detail == null ? Range == view :
        Range.Left <= view.Left && view.Right <= Range.Right;

    // Overview bins are only accurate at their original scale. A cache miss
    // leaves the last complete frame on screen until Page finishes reading.
    public static SeriesPage? Cached(LogicViewport view, SeriesPage? page, LiveStrip? overview)
    {
        if (page?.Covers(view) == true) return page;
        if (overview != null && view.Width > SampleTiming.MaxDepth &&
            view.Left == overview.First && view.Right == overview.End)
            return new(view, null, overview);
        return null;
    }
}

public sealed partial class LogicSeries
{
    public LogicCapture Timeline() => new(Rate, Count, _pins.Select(pin => new LogicChannel(pin, "", false, [])).ToArray(), []);

    public bool Active(int pin)
    {
        int lane = Array.IndexOf(_pins, pin);
        if (lane < 0) return false;
        uint mask = 0x10001u << lane;
        return (_levels & mask) == mask;
    }

    // Keep a small margin for panning. A dense clock must not fill the heap just to paint a pixel.
    public SeriesPage Page(LogicViewport view, CancellationToken token = default)
    {
        Check(view);
        token.ThrowIfCancellationRequested();
        if (view.Width <= SampleTiming.MaxDepth)
        {
            long pad = Math.Clamp(view.Width / 4, 4096, 1 << 20);
            LogicViewport area = new(Math.Max(0, view.Left - pad), Math.Min(Count, view.Right + pad));
            if (ReadEdges(area, _pins, 1_000_000, token) is { } detail)
                return new(area, detail, null);
        }
        return new(view, null, View(view, token));
    }

    // Read only the selected buses. Spanning many files does not split a transaction.
    // Count is the exclusive right bound, so the decoder cannot finish a byte off screen.
    public LogicCapture DecoderInput(LogicViewport view, LogicPlan plan, CancellationToken token = default)
    {
        Check(view);
        var pins = plan.Buses.SelectMany(b => b.Pins).Distinct().ToArray();
        return ReadEdges(view, pins, LogicCapture.EdgeLimit, token) ??
            throw new InvalidDataException("解码信号超过 1600 万次跳变，请放大波形或减少解码通道。");
    }

    public LogicCapture ProbeInput(LogicViewport view, int pin, CancellationToken token = default)
    {
        Check(view);
        return ReadEdges(view, [pin], 2049, token, probe: true)!;
    }

    private LogicCapture? ReadEdges(LogicViewport view, int[] pins, int budget, CancellationToken token, bool probe = false)
    {
        var channels = new List<LogicChannel>();
        // The preceding level is needed to recognize a start bit exactly on the
        // left boundary. The first possible transition is still view.Left.
        var bounds = new LogicViewport(Math.Max(0, view.Left - 1), view.Right);
        foreach (int pin in pins)
        {
            token.ThrowIfCancellationRequested();
            var cursor = new LaneCursor(this, pin, bounds, token);
            bool initial = cursor.High(bounds.Left), level = initial;
            long at = bounds.Left;
            var edges = new List<long>();
            while (cursor.Change(at, level, true) is long edge)
            {
                if (--budget < 0) return null;
                edges.Add(edge);
                if (probe && budget == 0) break;
                at = edge;
                level = !level;
            }
            channels.Add(new(pin, "", initial, edges.ToArray()));
        }
        return new(Rate, view.Right, channels.ToArray(), []);
    }

    public LogicPulse? Pulse(int pin, long sample, bool flip = false, CancellationToken token = default)
    {
        if (sample < 0 || sample >= Count) return null;
        var cursor = new LaneCursor(this, pin, new(0, Count), token);
        bool high = cursor.High(sample);
        if (cursor.Change(sample, high, true) is not long end ||
            cursor.Change(sample, high, false) is not long start) return null;
        long? other = cursor.Change(end, !high, true) - end ?? start - cursor.Change(start - 1, !high, false);
        return new(pin, start, end, high ^ flip, other);
    }

    public long? AdjacentEdge(int pin, long sample, bool forward, CancellationToken token = default)
    {
        long from = forward ? Math.Max(0, sample) : Math.Min(Count, sample) - 1;
        if (from < 0 || from >= Count) return null;
        var cursor = new LaneCursor(this, pin, new(0, Count), token);
        return cursor.Change(from, cursor.High(from), forward);
    }

    // One bounded lane buffer. Constant segments need no decompression. Search in
    // both directions so a long idle gap never turns a file boundary into an edge.
    private sealed class LaneCursor(LogicSeries source, int pin, LogicViewport view, CancellationToken token)
    {
        private readonly int _lane = Array.IndexOf(source._pins, pin);
        private int _segment = -1;
        private long _first, _end, _base;
        private ulong[] _words = [];
        private bool? _constant;

        private void Load(long at)
        {
            token.ThrowIfCancellationRequested();
            if (_lane < 0) throw new ArgumentException($"未找到 CH{pin}。");
            int index = (int)(at / source._depth);
            if (index == _segment) return;
            _segment = index;
            long start = (long)index * source._depth;
            int size = (int)Math.Min(source.Count - start, source._depth);
            _first = Math.Max(start, view.Left);
            _end = Math.Min(start + size, view.Right);
            uint levels = (source._overview[index] >> _lane) & 0x10001u;
            if (levels is 1 or 0x10000)
            {
                source.SegmentPath(index);
                _constant = levels == 1;
                return;
            }
            _constant = null;
            _base = _first & ~63L;
            int words = (int)((_end - _base + 63) / 64);
            if (_words.Length < words) _words = new ulong[words];
            using var zip = source.Segment(index);
            Read(zip, $"L-{pin}/0", (size + 63) / 64 * 8, (int)((_base - start) / 8),
                MemoryMarshal.AsBytes(_words.AsSpan(0, words)), token);
        }

        public bool High(long at)
        {
            Load(at);
            return _constant ?? ((_words[(at - _base) / 64] >> (int)(at & 63)) & 1) != 0;
        }

        public long? Change(long at, bool high, bool forward)
        {
            ulong invert = high ? ulong.MaxValue : 0;
            while (at >= view.Left && at < view.Right)
            {
                Load(at);
                if (_constant is bool fixedLevel)
                {
                    if (high != fixedLevel) return forward ? at : at + 1;
                }
                else
                {
                    int word = (int)((at - _base) / 64);
                    int shift = (int)(at & 63);
                    ulong mask = forward ? ulong.MaxValue << shift : ulong.MaxValue >> (63 - shift);
                    int last = (int)((_end - 1 - _base) / 64);
                    while (word >= 0 && word <= last)
                    {
                        ulong bits = (_words[word] ^ invert) & mask;
                        if (bits != 0)
                        {
                            long found = _base + word * 64 + (forward ? BitOperations.TrailingZeroCount(bits) :
                                63 - BitOperations.LeadingZeroCount(bits));
                            if (found < _first || found >= _end) return null;
                            return forward ? found : found + 1;
                        }
                        mask = ulong.MaxValue;
                        word += forward ? 1 : -1;
                    }
                }
                at = forward ? _end : _first - 1;
            }
            return null;
        }
    }
}
