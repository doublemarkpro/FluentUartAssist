namespace FluentUartAssist.Core;

// Capture before UI preview queues can evict events. Producer callbacks never perform disk or UI work.
public sealed class BenchRecorder
{
    private readonly Lock _gate = new();
    private TrafficLog? _serial;
    private readonly List<BenchEvent> _events = [];
    private long _cost;
    private bool _full;
    private volatile bool _running;
    public bool Running => _running;
    public (int Count, long Bytes, bool Full) Status { get { lock (_gate) return (_events.Count, _cost, _full); } }

    public void Start(TrafficLog serial)
    {
        lock (_gate)
        {
            if (_serial != null) throw new InvalidOperationException("正在记录。");
            _events.Clear();
            _full = false;
            _cost = 0;
            _serial = serial;
            serial.Appended += Serial;
            _running = true;
        }
    }

    private void Serial(TrafficEntry e) => Append(BenchEvent.From(e));
    internal void Network(NetworkEvent e)
    {
        if (_running) Append(BenchEvent.From(e));
    }

    private void Append(BenchEvent entry)
    {
        lock (_gate)
        {
            if (!_running) return;
            if (_events.Count == BenchReplay.MaxRecords || _cost + entry.Cost > BenchReplay.MaxBytes)
            {
                _full = true;
                _running = false;
                return;
            }
            _cost += entry.Cost;
            _events.Add(entry);
        }
    }

    public BenchReplay Preview()
    {
        BenchEvent[] recent;
        long epoch;
        lock (_gate)
        {
            epoch = _events.Count > 0 ? _events[0].UtcTicks : 0;
            recent = _events.Skip(Math.Max(0, _events.Count - 1000)).ToArray();
        }
        return new(recent, epoch);
    }

    public BenchReplay Stop()
    {
        BenchEvent[] rows;
        lock (_gate)
        {
            _running = false;
            if (_serial != null) _serial.Appended -= Serial;
            _serial = null;
            rows = _events.ToArray();
            _events.Clear();
        }
        return new(rows);
    }
}
