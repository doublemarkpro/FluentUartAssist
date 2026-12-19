namespace FluentUartAssist.Core;

// Keep channel IDs stable. Only the visible rows take part in the insertion.
public sealed class LogicChannelMove
{
    private readonly int[] _order, _slots;
    private readonly double _height;
    public int From { get; }
    public int To { get; private set; }
    public double Top { get; private set; }

    public LogicChannelMove(int[] order, IReadOnlySet<int> visible, int from, double height)
    {
        _order = order;
        _slots = Enumerable.Range(0, order.Length).Where(i => visible.Contains(order[i])).ToArray();
        if (from < 0 || from >= _slots.Length || height <= 0) throw new ArgumentOutOfRangeException();
        From = To = from;
        _height = height;
        Top = from * height;
    }

    public void Update(double delta)
    {
        Top = Math.Clamp(From * _height + delta, 0, (_slots.Length - 1) * _height);
        To = (int)Math.Floor(Top / _height + .5);
    }

    private int Slot(int index)
    {
        if (index == From) return To;
        if (index > From && index <= To) return index - 1;
        if (index < From && index >= To) return index + 1;
        return index;
    }

    public double Position(int index) => index == From ? Top : Slot(index) * _height;

    public int[] Result()
    {
        var result = _order.ToArray();
        for (int i = 0; i < _slots.Length; i++)
            result[_slots[Slot(i)]] = _order[_slots[i]];
        return result;
    }
}
