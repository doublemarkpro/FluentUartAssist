namespace FluentUartAssist.Core;

// Offsets are shared by drawing, hit testing, frame location and drag previews.
public sealed class LogicLaneLayout
{
    private readonly double[] _tops;
    public int[] Pins { get; }
    public double Total => _tops[^1];
    public double Top(int index) => _tops[index];
    public double Height(int index) => _tops[index + 1] - _tops[index];

    public LogicLaneLayout(IEnumerable<int> visible, Func<int, double> height)
    {
        Pins = visible.ToArray();
        _tops = new double[Pins.Length + 1];
        for (int i = 0; i < Pins.Length; i++)
        {
            double size = height(Pins[i]);
            if (size <= 0 || !double.IsFinite(size)) throw new ArgumentOutOfRangeException(nameof(height));
            _tops[i + 1] = _tops[i] + size;
        }
    }

    public int IndexAt(double y)
    {
        if (y < 0 || y >= Total) return -1;
        int i = Array.BinarySearch(_tops, y);
        return i < 0 ? ~i - 1 : i;
    }
}

// Keep channel IDs stable. Only the visible rows take part in the insertion.
public sealed class LogicChannelMove
{
    private readonly int[] _order, _slots;
    private readonly LogicLaneLayout _layout;
    public int From { get; }
    public int To { get; private set; }
    public double Top { get; private set; }

    public LogicChannelMove(int[] order, IReadOnlySet<int> visible, int from, double height)
        : this(order, visible, from, _ => height) { }

    public LogicChannelMove(int[] order, IReadOnlySet<int> visible, int from, Func<int, double> height)
    {
        _order = order;
        _slots = Enumerable.Range(0, order.Length).Where(i => visible.Contains(order[i])).ToArray();
        _layout = new(order.Where(visible.Contains), height);
        if (from < 0 || from >= _slots.Length) throw new ArgumentOutOfRangeException(nameof(from));
        From = To = from;
        Top = _layout.Top(from);
    }

    public void Update(double delta)
    {
        double height = _layout.Height(From);
        Top = Math.Clamp(_layout.Top(From) + delta, 0, _layout.Total - height);
        To = From;
        // Compare the leading edge to each neighbour's original midpoint.
        if (delta < 0)
            while (To > 0 && Top < _layout.Top(To) - _layout.Height(To - 1) / 2) To--;
        else
            while (To + 1 < _slots.Length && Top + height >= _layout.Top(To + 1) + _layout.Height(To + 1) / 2) To++;
    }

    private int Slot(int index)
    {
        if (index == From) return To;
        if (index > From && index <= To) return index - 1;
        if (index < From && index >= To) return index + 1;
        return index;
    }

    public double Position(int index) => index == From ? Top :
        _layout.Top(index) + (Slot(index) - index) * _layout.Height(From);

    public int[] Result()
    {
        var result = _order.ToArray();
        for (int i = 0; i < _slots.Length; i++)
            result[_slots[Slot(i)]] = _order[_slots[i]];
        return result;
    }
}
