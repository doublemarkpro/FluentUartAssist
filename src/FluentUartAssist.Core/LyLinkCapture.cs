using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkFrame(LyLinkMeter Meter, LyLinkSample[] Samples, uint Lost, string Source);

/// <summary>Called serially on a worker. Select the probe's private cursor if present, otherwise drain its shared FIFO once.</summary>
public sealed class LyLinkCapture(LyLinkClient client, bool readQueue = true)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private uint? _cursor;
    // A batch can report loss before it has a usable point. Zero means a gap of unknown duration.
    private double? _pendingGapSeconds;
    private double _time, _lastRead;
    private bool _started, _hasPoint;
    private bool _snapshot = !readQueue;
    private int _empty;

    public LyLinkFrame Poll()
    {
        var meter = client.ReadMeter();
        if (!meter.Present) return new(meter, [], 0, "无传感器");

        uint lost = 0;
        if (!_snapshot)
        {
            var data = new List<LyLinkSample>();
            try
            {
                if (!_started)
                {
                    var head = client.ReadBatch(null);
                    _cursor = head.Cursor;
                    // Firmware without an M2 cursor can contain minutes of old measurements.
                    for (int i = 0; _cursor == null && head.Samples.Length == 60; i++)
                    {
                        if (i >= 42 || _clock.Elapsed.TotalSeconds > 3)
                            throw new NotSupportedException("采样缓冲区没有追上当前时刻。");
                        head = client.ReadBatch(null);
                    }
                    _started = true;
                    _lastRead = _clock.Elapsed.TotalSeconds;
                    return new(meter, [], 0, _cursor.HasValue ? "独立读取" : "共享队列");
                }

                for (int i = 0; i < 8; i++)
                {
                    var batch = client.ReadBatch(_cursor);
                    if (_cursor.HasValue && batch.Cursor == null) throw new InvalidDataException("功耗游标丢失，请重连。");
                    _cursor = batch.Cursor;
                    lost += batch.Dropped;
                    if (batch.Dropped != 0)
                        _pendingGapSeconds = _pendingGapSeconds.GetValueOrDefault() +
                            (batch.RateHz > 0 ? (double)batch.Dropped / batch.RateHz : 0);
                    foreach (var point in batch.Samples)
                    {
                        if (point.Seconds <= 0 && batch.RateHz == 0) continue;
                        double interval = point.Seconds > 0 ? point.Seconds : 1d / batch.RateHz;
                        _time += _pendingGapSeconds.GetValueOrDefault();
                        if (_hasPoint) _time += interval;
                        data.Add(point with { Seconds = _time, Gap = _pendingGapSeconds.HasValue || interval > .5 });
                        _hasPoint = true;
                        _pendingGapSeconds = null;
                    }
                    if (batch.Samples.Length < 60) break;
                }
                if (data.Count == 0 && ++_empty >= 6) _snapshot = true;
            }
            catch (NotSupportedException) { _snapshot = true; }
            // Keep any completed batches if a later read in this poll triggered fallback.
            if (data.Count > 0) { _empty = 0; _lastRead = _clock.Elapsed.TotalSeconds; }
            if (data.Count > 0 || !_snapshot)
                return new(meter, data.ToArray(), lost, _cursor.HasValue ? "独立读取" : "共享队列");
        }

        // The host interval already includes any gap since the previous point.
        double now = _clock.Elapsed.TotalSeconds;
        if (_hasPoint) _time += now - _lastRead;
        var sample = new LyLinkSample(_time, meter.Volts, meter.Milliamps,
            _pendingGapSeconds.HasValue || (_hasPoint && now - _lastRead > .6));
        _pendingGapSeconds = null;
        _lastRead = now;
        _hasPoint = true;
        return new(meter, [sample], lost, "状态轮询");
    }
}

/// <summary>Bounded recent history. Pausing pins a copy for chart inspection without stopping the hardware.</summary>
public sealed class LyLinkHistory
{
    // A circular history keeps appending O(batch size) even at 1 kHz with a five minute window.
    private sealed class Buffer(int limit) : IReadOnlyList<LyLinkSample>
    {
        private LyLinkSample[] items = [];
        private int head;
        public int Count { get; private set; }
        public LyLinkSample this[int i] => i < 0 || i >= Count ? throw new ArgumentOutOfRangeException(nameof(i))
            : items[(head + i) % items.Length];
        public void RemoveFirst()
        {
            head = (head + 1) % items.Length;
            Count--;
        }
        public void Add(LyLinkSample sample)
        {
            if (Count == limit) RemoveFirst();
            if (Count == items.Length)
            {
                var bigger = new LyLinkSample[Math.Min(limit, Math.Max(1024, Count * 2))];
                for (int i = 0; i < Count; i++) bigger[i] = this[i];
                items = bigger;
                head = 0;
            }
            items[(head + Count++) % items.Length] = sample;
        }
        public IEnumerator<LyLinkSample> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private readonly int seconds;
    private readonly Buffer _buffer;
    public LyLinkHistory(int duration = 60)
    {
        if (duration is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(duration));
        seconds = duration;
        _buffer = new(duration * 1000 + 5000);
    }
    private LyLinkSample[]? _frozen;
    public bool Paused => _frozen != null;
    public IReadOnlyList<LyLinkSample> Points => _frozen ?? (IReadOnlyList<LyLinkSample>)_buffer;

    public void Append(LyLinkSample[] samples)
    {
        if (samples.Length == 0) return;
        foreach (var sample in samples) _buffer.Add(sample);
        double begin = _buffer[^1].Seconds - seconds;
        while (_buffer.Count > 0 && _buffer[0].Seconds < begin) _buffer.RemoveFirst();
    }

    public void Pause(bool hold) => _frozen = hold ? [.. _buffer] : null;

    public LyLinkSample[] Window(int seconds)
    {
        var points = Points;
        if (points.Count == 0) return [];
        double begin = points[^1].Seconds - seconds;
        return points.Where(s => s.Seconds >= begin).ToArray();
    }

    public static string Export(IEnumerable<LyLinkSample> points)
    {
        var text = new StringBuilder("Time_s,Voltage_V,Current_mA,Power_mW,Gap\r\n");
        foreach (var p in points)
            text.Append(CultureInfo.InvariantCulture, $"{p.Seconds:F6},{p.Volts:F6},{p.Milliamps:F3},{p.Milliwatts:F6},{(p.Gap ? 1 : 0)}\r\n");
        return text.ToString();
    }
}
