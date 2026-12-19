using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class SerialToolLayoutTests
{
    [Theory]
    [InlineData(568, 720, true, 394)]
    [InlineData(963, 380, true, 380)]
    [InlineData(964, 620, false, 380)]
    [InlineData(972, 380, false, 380)]
    [InlineData(972, 720, false, 388)]
    [InlineData(1440, 720, false, 720)]
    public void ChoosePanelWithoutShrinkingTheLogBelowItsControls(int width, int preferred, bool overlay, int expected)
    {
        var result = SerialToolLayout.Arrange(width, preferred);
        Assert.Equal(overlay, result.Overlay);
        Assert.Equal(expected, result.PanelWidth);
        if (!overlay) Assert.True(width - 12 - result.PanelWidth >= 572);
    }

    [Fact]
    public void HidingUnusedToolsFreesRoomForCaptions()
    {
        Assert.False(SerialToolLayout.ShowLabels(640, 5));
        Assert.True(SerialToolLayout.ShowLabels(640, 3));
        Assert.True(SerialToolLayout.ShowLabels(972, 5));
    }
}
