using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class ChannelMoveTests
{
    [Fact]
    public void DragShiftsPeersOnlyAfterCrossingTheirMidpoint()
    {
        int[] order = [0, 1, 4, 6, 7];
        var drag = new LogicChannelMove(order, new HashSet<int> { 0, 4, 6, 7 }, 0, 57);
        drag.Update(28);
        Assert.Equal(28, drag.Position(0));
        Assert.Equal(57, drag.Position(1));
        drag.Update(29);
        Assert.Equal(0, drag.Position(1));
        Assert.Equal(114, drag.Position(2));
        Assert.Equal(new[] { 4, 1, 0, 6, 7 }, drag.Result());

        drag.Update(220);
        Assert.Equal(3, drag.To);
        Assert.Equal(171, drag.Position(0));
        Assert.Equal(new[] { 4, 1, 6, 7, 0 }, drag.Result());
        Assert.Equal(new[] { 0, 1, 4, 6, 7 }, order);
        drag.Update(0);
        Assert.Equal(order, drag.Result());
    }

    [Fact]
    public void UpwardMovePreservesHiddenSlotsAndExistingCustomOrder()
    {
        int[] order = [7, 3, 9, 0, 2];
        var drag = new LogicChannelMove(order, new HashSet<int> { 7, 0, 9 }, 2, 57);
        drag.Update(-500);
        Assert.Equal(0, drag.To);
        Assert.Equal(0, drag.Position(2));
        Assert.Equal(57, drag.Position(0));
        Assert.Equal(114, drag.Position(1));
        Assert.Equal(new[] { 0, 3, 7, 9, 2 }, drag.Result());
    }

    [Fact]
    public void SingleVisibleChannelCannotDisplaceHiddenOnes()
    {
        int[] order = [2, 5, 7];
        var drag = new LogicChannelMove(order, new HashSet<int> { 5 }, 0, 57);
        drag.Update(200);
        Assert.Equal(0, drag.To);
        Assert.Equal(order, drag.Result());
    }
}
