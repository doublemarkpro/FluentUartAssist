using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class PageOrderTests
{
    private static readonly string[] Pages = ["Terminal", "Network", "Logic", "Settings", "About"];

    [Theory]
    [InlineData("", "Terminal,Network,Logic,Settings,About")]
    [InlineData("unknown,old", "Terminal,Network,Logic,Settings,About")]
    [InlineData("Logic,Logic,old", "Logic,Terminal,Network,Settings,About")]
    [InlineData("About,Terminal,Settings,Logic,Network", "About,Terminal,Settings,Logic,Network")]
    [InlineData("Network,Terminal,About,Settings", "Network,Terminal,Logic,About,Settings")]
    public void RestoreKnownPagesOnceAndKeepTheFooter(string saved, string expected)
    {
        var preferences = new Preferences { PageOrder = saved };
        Assert.Equal(expected.Split(','), preferences.OrderedPages(Pages));
    }

    [Fact]
    public void PageOrderIsIndependentOfSerialToolsAndIconMode()
    {
        string file = Path.GetTempFileName();
        try
        {
            var prefs = new Preferences
            {
                IconOnly = true, PageOrder = "Logic,Terminal,Network,About,Settings",
                ToolOrder = "History,Library,Batch,Answer,Check,Ascii"
            };
            LocalFiles.Save(file, prefs);
            var loaded = Preferences.Load(file);
            Assert.Equal(prefs, loaded);
            Assert.Equal(prefs.PageOrder.Split(','), loaded.OrderedPages(Pages));
        }
        finally { File.Delete(file); }
    }
}
