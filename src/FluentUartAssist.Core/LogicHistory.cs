using System.Numerics;

namespace FluentUartAssist.Core;

// The live strip only knows which levels occurred in a pixel. Keep exact edges independently
// of the raw trigger ring, so zooming a stopped trace never extrapolates preview pixels.
internal sealed class LogicHistory
{
    private sealed class Lane
    {
        private const int Size = 8192;
        private readonly List<long[]> _blocks = [];
        private int _count;
        public bool Initial;

        public void Add(long sample)
        {
            int offset = _count++ % Size;
            if (offset == 0) _blocks.Add(new long[Size]);
            _blocks[^1][offset] = sample;
        }

        public long[] Finish()
        {
            var result = new long[_count];
            for (int i = 0; i < _blocks.Count; i++)
                Array.Copy(_blocks[i], 0, result, i * Size, Math.Min(Size, _count - i * Size));
            _blocks.Clear();
            return result;
        }

        public void Clear() => _blocks.Clear();
    }

    private readonly Lane[] _lanes;
    private readonly int _limit;
    public int Edges { get; private set; }
    public bool NearLimit => _limit - Edges < 64 * _lanes.Length;
    public bool Overflow { get; private set; }

    public LogicHistory(int channels, int limit = LogicCapture.EdgeLimit)
    {
        _lanes = Enumerable.Range(0, channels).Select(_ => new Lane()).ToArray();
        _limit = limit;
    }

    public void Append(int index, long first, ulong word, ulong previous)
    {
        if (Overflow) return;
        var lane = _lanes[index];
        if (first == 0)
        {
            previous = word & 1;
            lane.Initial = previous != 0;
        }
        ulong changes = word ^ (word << 1 | previous);
        while (changes != 0)
        {
            if (Edges == _limit)
            {
                Overflow = true;
                foreach (var item in _lanes) item.Clear();
                return;
            }
            lane.Add(first + BitOperations.TrailingZeroCount(changes));
            Edges++;
            changes &= changes - 1;
        }
    }

    public LogicCapture Finish(LogicSampling settings, long received, long? trigger)
    {
        if (Overflow) throw new InvalidOperationException("全程跳变超过波形载入上限。");
        var channels = settings.Pins.Select((pin, i) =>
            new LogicChannel(pin.Id, "", _lanes[i].Initial, _lanes[i].Finish())).ToArray();
        return new(settings.Rate, received, channels, []) { TriggerSample = trigger < received ? trigger : null };
    }
}
