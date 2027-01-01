using System.Globalization;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkPowerAnalysisTests
{
    private static readonly LyLinkSample[] Data =
    [
        new(1, 2, 1), new(1.5, 2, 5), new(3, 4, 5),
        new(4, 3, -3, true), new(6, 3, -1)
    ];

    [Fact]
    public void IntegratesActualIntervalsWithAbsoluteCurrentForPowerButSignedCharge()
    {
        var current = LyLinkPowerAnalysis.Measure(Data, 0)!;
        Assert.Equal(1, current.Start);
        Assert.Equal(6, current.End);
        Assert.Equal(5, current.Duration);
        Assert.Equal(1, current.Gaps);
        Assert.Equal(4, current.CoveredSeconds);
        Assert.Equal(-3, current.Minimum);
        Assert.Equal(5, current.Maximum);
        Assert.Equal(1.25, current.Mean);
        Assert.Equal(5, current.ChargeMillicoulombs);
        Assert.Equal(37.5, current.EnergyMillijoules);
        Assert.Equal(11.5 / 4, LyLinkPowerAnalysis.Measure(Data, 1)!.Mean);
        Assert.Equal(37.5 / 4, LyLinkPowerAnalysis.Measure(Data, 2)!.Mean);
    }

    [Fact]
    public void ReverseCursorsIncludeBothBoundaryPointsAndCountOnlyInteriorGaps()
    {
        var samples = LyLinkPowerAnalysis.Slice(Data, 6, 4);
        Assert.Equal(Data[3..], samples);
        var stats = LyLinkPowerAnalysis.Measure(samples, 0)!;
        Assert.Equal(0, stats.Gaps);
        Assert.Equal(-2, stats.Mean);
        Assert.Equal(-4, stats.ChargeMillicoulombs);
        Assert.Equal(12, stats.EnergyMillijoules);
        Assert.Equal(samples, LyLinkPowerAnalysis.Slice(Data, 4, 6));
    }

    [Fact]
    public void AnEmptyRangeOrSingleReadingNeverFabricatesDuration()
    {
        Assert.Null(LyLinkPowerAnalysis.Measure([], 0));
        Assert.Empty(LyLinkPowerAnalysis.Slice(Data, 3.2, 3.8));
        var stats = LyLinkPowerAnalysis.Measure(LyLinkPowerAnalysis.Slice(Data, 3, 3), 0)!;
        Assert.Equal(1, stats.Count);
        Assert.Null(stats.Mean);
        Assert.Equal(0, stats.CoveredSeconds);
        var gap = LyLinkPowerAnalysis.Measure(LyLinkPowerAnalysis.Slice(Data, 3, 4), 0)!;
        Assert.Equal(1, gap.Gaps);
        Assert.Null(gap.Mean);
        Assert.Equal(0, gap.EnergyMillijoules);
    }

    [Fact]
    public void NearestSnapsOnlyToRealSamplesAndDoesNotBridgeMissingData()
    {
        Assert.Equal(-1, LyLinkPowerAnalysis.Nearest([], 1, .1));
        Assert.Equal(-1, LyLinkPowerAnalysis.Nearest(Data, .1, .1));
        Assert.Equal(-1, LyLinkPowerAnalysis.Nearest(Data, 3.4, .01));
        Assert.Equal(-1, LyLinkPowerAnalysis.Nearest(Data, 7, .01));
        Assert.Equal(2, LyLinkPowerAnalysis.Nearest(Data, 3.005, .01));
        Assert.Equal(3, LyLinkPowerAnalysis.Nearest(Data, 3.995, .01));
        Assert.Equal(4, LyLinkPowerAnalysis.Nearest(Data, 5.8, .01));
    }

    [Theory]
    [InlineData(10, 500, 6)]
    [InlineData(2, 500, 3)]
    [InlineData(2, 0, 6)]
    [InlineData(2, -1, 6)]
    [InlineData(.5, 1, 5)]
    public void WindowRespectsBothEdgesOfRetainedHistory(double duration, double offset, double end)
    {
        Assert.Equal(end, LyLinkPowerAnalysis.End(Data, duration, offset));
    }

    [Fact]
    public void ExportsAreCultureIndependentAndKeepMissingDataVisible()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.EndsWith("1,6,4,5,1,mA,-3,5,1.25,37.5,5\r\n", LyLinkPowerAnalysis.Measure(Data, 0)!.Csv(0));
            Assert.Contains("4.000000,3.000000,-3.000,9.000000,1", LyLinkHistory.Export(Data));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public void DemoHasTwoGapsAndOneInTheDefaultView()
    {
        var data = LyLinkPowerAnalysis.Demo();
        var stats = LyLinkPowerAnalysis.Measure(data, 2)!;
        Assert.Equal(60, stats.Duration);
        Assert.Equal(2, stats.Gaps);
        Assert.Equal(58.48, stats.CoveredSeconds, 7);
        Assert.Equal(1, LyLinkPowerAnalysis.Measure(LyLinkPowerAnalysis.Slice(data, 50, 60), 2)!.Gaps);
    }

    [Fact]
    public void InvalidIntervalsAndReadingsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LyLinkPowerAnalysis.End(Data, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LyLinkPowerAnalysis.Slice(Data, 0, double.NaN));
        Assert.Throws<InvalidDataException>(() => LyLinkPowerAnalysis.Measure([Data[1], Data[0]], 0));
        Assert.Throws<InvalidDataException>(() => LyLinkPowerAnalysis.Measure([new(0, 3, double.NaN)], 1));
    }
}
