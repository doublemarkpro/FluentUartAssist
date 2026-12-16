using System.Drawing;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class NetworkWindowLayoutTests
{
    [Theory]
    [InlineData(-1920, -150, -1920, -150)]
    [InlineData(-1, 929, -900, 55)]
    [InlineData(-1000, 0, -1075, -20)]
    public void DragToSecondMonitorKeepsWindowInWorkArea(int x, int y, int left, int top)
    {
        var area = new Rectangle(-1920, -150, 1920, 1080);
        var result = NetworkWindowLayout.Place(area, 1.25, new Point(x, y));
        Assert.Equal(new Rectangle(left, top, 900, 875), result);
    }

    [Fact]
    public void ButtonLaunchRespectsTaskbarAndSmallWorkArea()
    {
        Assert.Equal(new Rectangle(1184, 230, 720, 700),
            NetworkWindowLayout.Place(new(0, 40, 1920, 1080), 1, null));
        var small = new Rectangle(10, 40, 960, 800);
        Assert.Equal(small, NetworkWindowLayout.Place(small, 1.5, null));
    }

    [Theory]
    [InlineData(1921, 1, 960)]
    [InlineData(1180, 1, 640)]
    [InlineData(1475, 1.25, 800)]
    [InlineData(1474, 1.25, null)]
    public void TilingReservesBothMinimumWidths(int width, double scale, int? split) =>
        Assert.Equal(split, NetworkWindowLayout.TerminalWidth(width, scale, 640));
}
