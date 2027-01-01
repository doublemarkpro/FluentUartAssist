using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkLayoutTests
{
    private static readonly string[] Pages =
        ["NavTerminal", "NavNetwork", "NavBluetooth", "NavFlash", "NavLyLink", "NavGerber", "NavSettings", "NavUpdate"];

    [Theory]
    [InlineData("")]
    [InlineData("NavTerminal,NavNetwork,NavBluetooth,NavFlash,NavGerber,NavSettings,NavUpdate")]
    [InlineData("NavTerminal,NavNetwork,NavFlash,NavGerber,NavSettings,NavUpdate")]
    public void NewAndPreviousVersionsPlaceLyLinkAfterFlash(string saved)
    {
        var prefs = new Preferences { PageOrder = saved };
        Assert.Equal(Pages, prefs.OrderedPages(Pages));
    }

    [Fact]
    public void MigrationKeepsUserOrderAndPinnedFooterIncludingFlash()
    {
        var prefs = new Preferences
        {
            PageOrder = "NavGerber,NavNetwork,NavBluetooth,NavTerminal,NavUpdate,NavFlash,NavSettings"
        };
        Assert.Equal(["NavGerber", "NavNetwork", "NavBluetooth", "NavTerminal", "NavUpdate", "NavLyLink", "NavFlash", "NavSettings"],
            prefs.OrderedPages(Pages));
    }

    [Fact]
    public void ReorderedLyLinkIsNotMovedOrDuplicatedOnNextLaunch()
    {
        string[] custom = ["NavLyLink", "NavGerber", "NavTerminal", "NavNetwork", "NavBluetooth", "NavFlash", "NavUpdate", "NavSettings"];
        var prefs = new Preferences { PageOrder = string.Join(',', custom) + ",NavLyLink" };
        Assert.Equal(custom, prefs.OrderedPages(Pages));
    }
}
