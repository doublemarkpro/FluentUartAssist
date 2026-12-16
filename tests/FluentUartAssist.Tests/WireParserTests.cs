using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class WireParserTests
{
    [Fact]
    public void FragmentedEscapesAndNoise()
    {
        var parser = new WireParser(new() { Header = [1, 2], FixedLength = 5, Check = "", Escaped = true, Fields = [] });
        List<WireFrame> found = [];
        foreach (byte b in new byte[] {1, 9, 1, 1, 2, 3, 0x7D, 0x5D, 8}) parser.Feed([b], default, found.Add);
        Assert.Equal(new byte[] { 1, 2, 3, 0x7D, 8 }, Assert.Single(found).Bytes);
        Assert.Equal(0, parser.Pending);
    }

    [Fact]
    public void ResyncAfterCorruptionAndTruncation()
    {
        var parser = new WireParser(new());
        List<WireFrame> found = [];
        var sample = FrameSpec.Sample();
        parser.Feed([.. sample[..9], .. sample, .. sample], default, found.Add);
        Assert.Equal(3, found.Count);
        Assert.False(found[0].Valid);
        Assert.Empty(found[0].Values);
        Assert.Equal(25.5, found[2].Values.Last().Number);
    }

    [Theory]
    [InlineData(true, 5, 0)]
    [InlineData(false, 0, 5)]
    public void EndianAndBounds(bool little, byte a, byte b)
    {
        var parser = new WireParser(new() { LengthOffset = 2, LengthSize = 2, Adjustment = 0, LittleEndian = little, Check = "SUM-8", Skip = 2 });
        List<WireFrame> found = [];
        parser.Feed([170,85,255,255,170,85,a,b,5], default, found.Add);
        Assert.Equal("长度无效", found[0].Status);
        Assert.True(found[1].Valid);
        Assert.Equal("长度不足", found[1].Values.Last().Status);
    }

    [Fact]
    public async Task OnlyRxAndNeverAcrossSessions()
    {
        var log = new TrafficLog();
        List<WireFrame> found = [];
        var sample = FrameSpec.Sample();
        await using (LogConsumer.ParseFrames(log, new(), found.Add))
        {
            log.Append(Direction.TX, sample);
            log.Append(Direction.RX, sample[..4]);
            log.BeginSession();
            log.Append(Direction.RX, sample[4..]);
            log.Append(Direction.RX, sample[..3]);
            log.Append(Direction.RX, sample[3..]);
        }
        Assert.True(Assert.Single(found).Valid);
    }

    [Fact]
    public void InvalidSettingsRejected()
    {
        Assert.Throws<ArgumentException>(() => new WireParser(new() { Header = [] }));
        Assert.Throws<ArgumentException>(() => new WireParser(new() { Check = "bad" }));
        Assert.Throws<ArgumentException>(() => new WireParser(new() { LengthOffset = 4095, LengthSize = 2 }));
        Assert.Throws<ArgumentException>(() => new WireParser(new() { FixedLength = 5 }));
    }
}
