using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicInteractionTests
{
    [Fact]
    public void MarkerHitFollowsZoomAndIgnoresClippedMarks()
    {
        var marks = TimeMarkers.Empty.Add(99).Add(150).Add(151).Add(200);
        Assert.Equal(0, marks.HitLine(100, 200, 500, 0));
        Assert.Equal(2, marks.HitLine(100, 200, 500, 245));
        Assert.Equal(0, marks.HitLine(100, 200, 500, 244));
        Assert.Equal(3, marks.HitLine(100, 200, 500, 254));
        Assert.Equal(4, marks.HitLine(100, 200, 500, 500));
        Assert.Equal(2, marks.HitLine(140, 160, 500, 255));
        Assert.Equal(0, marks.HitLine(140, 160, 500, 256));
        Assert.Equal(0, marks.HitLine(150, 150, 500, 250));
    }

    [Fact]
    public void SpiAndI2cCanJoinExistingUartAndDecodeTogether()
    {
        List<long> scl = [], sda = [5];
        bool last = false;
        int time = 10;
        foreach (int value in new[] { 0x54, 0xF1 })
        for (int bit = 7; bit >= -1; bit--)
        {
            scl.Add(time);
            bool level = bit >= 0 && (value & 1 << bit) != 0;
            if (last != level) sda.Add(time + 2);
            last = level;
            scl.Add(time + 6);
            time += 10;
        }
        sda.Add(time);
        var cap = new LogicCapture(1000000, 500, [
            new(0, "UART", true, []), new(1, "SPI_SCLK", false, [.. Enumerable.Range(1, 16).Select(n => n * 10L)]),
            new(2, "MOSI", true, []), new(3, "miso", false, []),
            new(4, "SDA", true, [.. sda]), new(5, "SCL", true, [.. scl])], []);
        var uart = new LogicBus(LogicKind.Uart, 0);
        var spi = LogicBus.Draft(LogicKind.Spi, cap, [uart]);
        var i2c = LogicBus.Draft(LogicKind.I2c, cap, [uart, spi]);
        Assert.Equal(new[] { 1, 2, 3 }, spi.Pins);
        Assert.Equal(new[] { 5, 4 }, i2c.Pins);
        var frames = LogicDecoder.Decode(cap, new([uart, spi, i2c]));
        Assert.Equal(255, frames.Single(f => f.Bus == "MOSI").Bytes.Single());
        Assert.Equal(0, frames.Single(f => f.Bus == "MISO").Bytes.Single());
        Assert.Equal(new byte[] { 0x54, 0xF1 }, frames.Single(f => f.Bus == "I²C").Bytes);
    }

    [Fact]
    public void UnnamedLinesPreferFreeChannelsAndCanBeRenamed()
    {
        var cap = new LogicCapture(1000000, 500, [new(0, "", true, []), new(4, "", true, []), new(7, "", false, [])], []);
        var uart = new LogicBus(LogicKind.Uart, 0);
        var bus = LogicBus.Draft(LogicKind.Spi, cap, [uart]);
        Assert.Equal(new[] { 4, 7 }, bus.Pins);
        var renamed = LogicBus.Draft(LogicKind.Spi, cap, [uart], ch => ch.Id switch { 4 => "MISO", 7 => "SCK", _ => "" });
        Assert.Equal((7, -1, 4, -1), (renamed.A, renamed.B, renamed.C, renamed.Select));
        Assert.Throws<ArgumentException>(() => LogicBus.Draft(LogicKind.I2c, cap with { Channels = [cap.Channels[0]] }, []));
    }
}
