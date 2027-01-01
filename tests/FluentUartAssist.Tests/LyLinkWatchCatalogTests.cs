using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkWatchCatalogTests
{
    private static readonly LyLinkContainer Pair = new("ctrl", 0x20000000, 8, false);
    private static readonly LyLinkContainer Flags = new("flags", 0x20000010, 2, true);
    private static readonly LyLinkSymbol[] Symbols =
    [
        new("ctrl.t", Pair.Address, 4, false, ".data", ValueTypeCode.Float32, Pair),
        new("ctrl.count", Pair.Address + 4, 4, false, ".data", ValueTypeCode.UInt32, Pair),
        new("flags[0]", Flags.Address, 1, true, ".bss", ValueTypeCode.Bool, Flags),
        new("flags[1]", Flags.Address + 1, 1, true, ".bss", ValueTypeCode.Bool, Flags),
        new("unknown", 0x20000020, 8, false, ".bss")
    ];

    [Fact]
    public void BrowseDistinguishesGroupsFromLeavesAndHidesAlreadySelectedAddresses()
    {
        var selected = new HashSet<uint> { Flags.Address + 1 };
        var rows = LyLinkWatchCatalog.Browse(Symbols, selected, LyLinkWatchScope.All, "");
        Assert.Collection(rows, row => Assert.Equal(new LyLinkWatchEntry(null, Pair, 2), row),
            row => Assert.Equal(new LyLinkWatchEntry(null, Flags, 1), row),
            row => Assert.Equal(Symbols[4], row.Symbol));
        Assert.Equal(Symbols.Take(2), LyLinkWatchCatalog.Browse(Symbols, selected,
            LyLinkWatchScope.Structure, "", Pair).Select(row => row.Symbol));
        Assert.Equal(Symbols[2], Assert.Single(LyLinkWatchCatalog.Browse(Symbols, selected,
            LyLinkWatchScope.Array, "", Flags)).Symbol);
        Assert.Empty(LyLinkWatchCatalog.Browse(Symbols, selected, LyLinkWatchScope.Array, "[1]"));
    }

    [Theory]
    [InlineData("ctrl.T", LyLinkWatchScope.All, 0)]
    [InlineData("uint32", LyLinkWatchScope.Structure, 1)]
    [InlineData("flags[0]", LyLinkWatchScope.Static, 2)]
    [InlineData("0x20000011", LyLinkWatchScope.Array, 3)]
    [InlineData(" .BSS ", LyLinkWatchScope.Global, 4)]
    [InlineData("", LyLinkWatchScope.Manual, 4)]
    public void SearchIncludesCollapsedMembers(string term, LyLinkWatchScope scope, int index)
    {
        var match = Assert.Single(LyLinkWatchCatalog.Browse(Symbols, new HashSet<uint>(), scope, term));
        Assert.Equal(Symbols[index], match.Symbol);
    }

    [Fact]
    public void FormattingPreservesIntegerBitsByteOrderAndCsvContent()
    {
        var item = new LyLinkWatchVariable(Symbols[4], ValueTypeCode.UInt64);
        var reading = item.Decode(0, [1, 0, 0, 0, 0, 0, 0x20, 0], 10, false);
        Assert.Equal("9007199254740993", reading.Format(LyLinkWatchFormat.Numeric));
        Assert.Equal("0x0020000000000001", reading.Format(LyLinkWatchFormat.Hex));
        Assert.Equal("0100000000002000", reading.Format(LyLinkWatchFormat.Bytes));
        Assert.Equal("9.007199E+015", reading.Format(LyLinkWatchFormat.Scientific));
        Assert.EndsWith("00000000 00000001", reading.Format(LyLinkWatchFormat.Binary));
        Assert.Contains("\"9007199254740993\",\"0100000000002000\"", LyLinkSeries.Export([reading]));
        var f = new LyLinkWatchVariable(Symbols[0], ValueTypeCode.Float32)
            .Decode(0, [0, 0, 0x80, 0xbf], 10, false);
        Assert.Equal("-1", f.Format(LyLinkWatchFormat.Numeric));
        Assert.Equal("0xBF800000", f.Format(LyLinkWatchFormat.Hex));
    }

    [Fact]
    public void PannedSnapshotsRetainEveryChannelOnBothEdgesAndClampOutsideRetention()
    {
        var data = new LyLinkSeries();
        for (int t = 0; t <= 80; t++)
            for (int ch = 0; ch < 2; ch++)
                data.Append([new(t, ch, "t", "Bool", 0x20000000, "True", "01", 1)]);
        data.Pause(true);
        data.Append([new(91, 0, "t", "Bool", 0x20000000, "False", "00", 0)]);
        Assert.Equal(20, data.Window(2, 0)[0].Seconds);
        Assert.Equal(new double[] { 30, 30, 31, 31, 32, 32 }, data.Window(2, 30).Select(x => x.Seconds));
        Assert.Equal(80, data.Window(2, 100)[^1].Seconds);
        Assert.Equal(data.Window(2), data.Window(2, double.NaN));
        data.Pause(false);
        Assert.Equal(91, data.Window(1)[^1].Seconds);
        Assert.Empty(data.Window(1, 85));
    }
}
