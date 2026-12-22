using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LogicWaveformTests
{
    private const uint Ink = 0xFF3388DD;

    [Theory]
    [InlineData(829, 1, 570)]
    [InlineData(1036, 2, 832)]
    [InlineData(1244, 2, 1)]
    [InlineData(1658, 3, 999)]
    public void MarkerAndLabelShareTheCenterOfTheRenderedEdge(int columns, int stroke, long offset)
    {
        var view = new LogicViewport(14723000, 14724000);
        long sample = view.Left + offset;
        var pixels = new uint[columns * 10];
        view.DrawSignal(new LogicChannel(0, "", false, [sample]), pixels, columns, stroke, Ink);
        var edge = Enumerable.Range(0, columns).Where(i => pixels[5 * columns + i] == Ink).ToArray();
        double center = (edge[0] + edge[^1] + 1) / 2d;
        double scale = columns / 829d;
        var flag = Assert.Single(LogicFlag.Arrange(TimeMarkers.Empty.Add(sample), view.Left, view.Right,
            829, 0, s => view.MarkerCenter(s, columns, stroke) / scale));
        Assert.Equal(center, flag.X * scale, 8);
        Assert.Equal(Math.Clamp(flag.X, 12, 817), flag.Left + flag.Width / 2, 8);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public void FlatLevelsStayOnTheirRailsAndClearThePreviousImage(bool high, int stroke)
    {
        var pixels = Enumerable.Repeat(Ink, 17 * 24).ToArray();
        var channel = new LogicChannel(0, "", !high, [50, 100]);
        new LogicViewport(50, 100).DrawSignal(channel, pixels, 17, stroke, Ink);
        for (int y = 0; y < 24; y++)
        {
            uint expected = (high ? y < stroke : y >= 24 - stroke) ? Ink : 0;
            Assert.All(pixels.Skip(y * 17).Take(17), p => Assert.Equal(expected, p));
        }
    }

    [Fact]
    public void AShortPulseAndAnOddGroupInOnePixelLeaveDifferentLevels()
    {
        var pixels = new uint[10 * 8];
        var channel = new LogicChannel(0, "", false, [100, 101, 500, 503, 509]);
        new LogicViewport(0, 1000).DrawSignal(channel, pixels, 10, 1, Ink);
        for (int row = 0; row < 8; row++)
        {
            Assert.Equal(Ink, pixels[row * 10 + 1]);
            Assert.Equal(Ink, pixels[row * 10 + 5]);
            Assert.Equal(row == 7 ? Ink : 0, pixels[row * 10 + 2]);
            Assert.Equal(row == 0 ? Ink : 0, pixels[row * 10 + 6]);
        }
    }

    [Theory]
    [InlineData(0, 10000, 937)]
    [InlineData(51, 986, 1249)]
    [InlineData(4995, 16, 1731)]
    [InlineData(500, 9131, 1)]
    [InlineData(63999990000, 9999, 1798)]
    public void EachColumnMatchesTheUnderlyingTransitions(long left, long span, int width)
    {
        var edges = Enumerable.Range(1, (int)span).Where(i => i % 87 is 1 or 2 or 5 || i % 241 == 0)
            .Select(i => left + i).ToArray();
        var channel = new LogicChannel(1, "", true, edges);
        var pixels = new uint[width * 24];
        new LogicViewport(left, left + span).DrawSignal(channel, pixels, width, 1, Ink);
        var transitions = new int[width];
        foreach (long edge in edges)
            if (edge < left + span) transitions[(edge - left) * width / span]++;
        bool level = true;
        for (int x = 0; x < width; x++)
        {
            for (int row = 0; row < 24; row++)
            {
                bool visible = transitions[x] != 0 || row == (level ? 0 : 23);
                Assert.Equal(visible ? Ink : 0, pixels[row * width + x]);
            }
            if (transitions[x] % 2 == 1) level = !level;
        }
    }

    [Fact]
    public void RepeatedZoomDoesNotMoveTheSignalOrChangeSamples()
    {
        var channel = new LogicChannel(0, "", false, [5, 500, 501, 2000, 2001, 3999]);
        var view = new LogicViewport(0, 4000);
        var before = new uint[797 * 36];
        var after = new uint[before.Length];
        view.DrawSignal(channel, before, 797, 2, Ink);
        var zoomed = view.Zoom(4000, .5, 120);
        zoomed.DrawSignal(channel, after, 797, 2, Ink);
        zoomed.Zoom(4000, .5, -120).DrawSignal(channel, after, 797, 2, Ink);
        Assert.Equal(before, after);
        Assert.Equal(new long[] { 5, 500, 501, 2000, 2001, 3999 }, channel.Edges);
    }
}
