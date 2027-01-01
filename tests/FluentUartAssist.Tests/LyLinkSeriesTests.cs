using System.Globalization;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkSeriesTests
{
    private static LyLinkWatchPoint Sample(double time, int channel = 0) =>
        new(time, channel, $"v{channel}", "float", 0x20000000u + (uint)channel * 4, "1.5", "00 00 C0 3F", 1.5);

    [Fact]
    public void CsvLabelsEverySampleWithItsSource()
    {
        foreach (var source in new[] { "SIM", "SWD" })
        {
            var rows = LyLinkSeries.Export([Sample(0), Sample(1)], source).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, rows.Length);
            Assert.EndsWith(",Source", rows[0]);
            Assert.All(rows.Skip(1), line => Assert.EndsWith("," + source, line));
        }
        Assert.Throws<ArgumentException>(() => LyLinkSeries.Export([Sample(0)], "unknown"));
    }

    [Fact]
    public void WindowsKeepAllChannelsOnBothBoundariesAndRetainActualTime()
    {
        var series = new LyLinkSeries();
        Assert.Empty(series.Window(5));
        series.Append([Sample(0), Sample(.125), Sample(55.124), Sample(55.125), Sample(55.125, 1)]);
        series.Append([Sample(60.125) with { Gap = true }, Sample(60.125, 1)]);
        Assert.Equal(.125, series.Points[0].Seconds);
        var window = series.Window(5);
        Assert.Equal([55.125, 55.125, 60.125, 60.125], window.Select(s => s.Seconds));
        Assert.Equal([0, 1, 0, 1], window.Select(s => s.Channel));
        Assert.True(window[2].Gap);
        Assert.False(window[3].Gap);
        series.Clear();
        Assert.Equal(4, window.Length);
        Assert.Empty(series.Points);
    }

    [Fact]
    public void RepeatedFreezePinsOneSnapshotWhileLiveSamplesExpire()
    {
        var series = new LyLinkSeries();
        series.Append([Sample(1), Sample(2)]);
        series.Pause(true);
        series.Append([Sample(70)]);
        series.Pause(true);
        Assert.True(series.Paused);
        Assert.Equal([Sample(1), Sample(2)], series.Window(10));
        series.Pause(false);
        Assert.Equal(Sample(70), Assert.Single(series.Points));
        series.Pause(true);
        series.Clear();
        Assert.False(series.Paused);
        series.Append([Sample(0)]);
        Assert.Equal(Sample(0), Assert.Single(series.Points));
    }

    [Fact]
    public void GrowingAfterWrapPreservesTimeOrderAndDenseStreamsStayBounded()
    {
        var series = new LyLinkSeries();
        for (int i = 0; i < 200; i++) series.Append([Sample(i)]);
        series.Append(Enumerable.Range(0, 100).Select(i => Sample(199 + i * .001)));
        Assert.Equal(160, series.Points.Count);
        Assert.Equal(140, series.Points[0].Seconds);
        Assert.Equal(199.099, series.Points[^1].Seconds, 9);
        series.Append(Enumerable.Range(0, 140000).Select(i => Sample(200 + i / 10000d)));
        Assert.Equal(131072, series.Points.Count);
        Assert.Equal(200.8928, series.Points[0].Seconds, 9);
        Assert.Equal(213.9999, series.Points[^1].Seconds, 9);
        Assert.Equal(50001, series.Window(5).Length);
    }

    [Fact]
    public void InvalidTimeOrChannelCannotReorderHistory()
    {
        var series = new LyLinkSeries();
        series.Append([Sample(3)]);
        foreach (double t in new[] { 2, double.NaN, double.NegativeInfinity, double.PositiveInfinity })
            Assert.Throws<ArgumentException>(() => series.Append([Sample(t)]));
        Assert.Throws<ArgumentException>(() => series.Append([Sample(4, -1)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => series.Window(0));
        Assert.Equal(Sample(3), Assert.Single(series.Points));
    }

    [Fact]
    public void CursorSnapsToSamplesWithoutBridgingGapsOrNonfiniteReadings()
    {
        LyLinkWatchPoint[] track = [Sample(2), Sample(3), Sample(6) with { Gap = true },
            Sample(7) with { Value = double.NaN }, Sample(8), Sample(9)];
        int Hit(double seconds) => LyLinkSeries.Nearest(track, seconds, .01);
        Assert.Equal(-1, LyLinkSeries.Nearest([], 0, .01));
        Assert.Equal(-1, Hit(1.9));
        Assert.Equal(1, Hit(2.8));
        Assert.Equal(-1, Hit(4.5));
        Assert.Equal(2, Hit(5.999));
        Assert.Equal(-1, Hit(7));
        Assert.Equal(-1, Hit(7.75));
        Assert.Equal(4, Hit(8.1));
        Assert.Equal(-1, Hit(9.1));
    }

    [Fact]
    public void AxesHandleFlatReadingsSubnormalFloatsAndOppositeDoubleExtremes()
    {
        var flat = new LyLinkWatchScale(-1, -1);
        Assert.Equal(.5, flat.Fraction(-1));
        Assert.Equal(-1, flat.Tick(.5));
        var tiny = new LyLinkWatchScale(0, 2 * double.Epsilon);
        Assert.Equal(.5, tiny.Fraction(double.Epsilon));
        Assert.Equal(double.Epsilon, tiny.Tick(.5));
        var large = new LyLinkWatchScale(-double.MaxValue, double.MaxValue);
        foreach (double fraction in new[] { 0, .25, .5, .75, 1 })
        {
            double tick = large.Tick(fraction);
            Assert.True(double.IsFinite(tick));
            Assert.Equal(fraction, large.Fraction(tick), 12);
        }
    }

    [Fact]
    public void CsvProtectsFormulaLikeElfMetadataWithoutChangingNegativeMeasurements()
    {
        foreach (char prefix in "=+-@")
        {
            string name = $" \t{prefix}foo(1,2)", type = $"{prefix}type";
            var point = Sample(1) with { Name = name, Type = type, Text = "-1.5", Hex = "00 00 C0 BF", Value = -1.5 };
            Assert.EndsWith($"1,0,\"'{name}\",\"'{type}\",0x20000000,\"-1.5\",\"00 00 C0 BF\",-1.5,0\r\n",
                LyLinkSeries.Export([point]));
        }
        var plain = Sample(2) with { Name = "tick-count", Type = "  uint32_t" };
        Assert.Contains("\"tick-count\",\"  uint32_t\"", LyLinkSeries.Export([plain]));
    }

    [Fact]
    public void CsvKeepsPreciseIntegerTextRawBytesAndEscapedNamesAcrossCultures()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var p = new LyLinkWatchPoint(.0123456789, 7, "计数,\"A\"", "uint64_t", 0x2000000C,
                "9007199254740993", "01 00 00 00 00 00 20 00", 9007199254740992d, true);
            Assert.Equal("Time_s,Channel,Name,Type,Address,Text,RawHex,Value,Gap\r\n" +
                "0.0123456789,7,\"计数,\"\"A\"\"\",\"uint64_t\",0x2000000C,\"9007199254740993\"," +
                "\"01 00 00 00 00 00 20 00\",9007199254740992,1\r\n" +
                "1.25,0,\"v0\",\"float\",0x20000000,\"1.5\",\"00 00 C0 3F\",1.5,0\r\n",
                LyLinkSeries.Export([p, Sample(1.25)]));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
