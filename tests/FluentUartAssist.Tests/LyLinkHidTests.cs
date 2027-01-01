using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

// Wire examples include the Windows report ID at offset 0. No connected probe is required.
public class LyLinkHidTests
{
    private static readonly byte[] Tag = [0x10, 2, 3, 4, 5, 6, 7, 0xf0];

    [Fact]
    public void CapabilityQueryUsesTheLegacyUntaggedLayout()
    {
        var frames = new LyLinkFrames(0x35, []);
        var request = Assert.Single(frames.Encode([0, 3, .. "LYH2"u8]));
        byte[] expected = [0, 0x35, 0, 6, 0, 0, 3, 0x4c, 0x59, 0x48, 0x32];
        Assert.Equal(65, request.Length);
        Assert.Equal(expected, request[..expected.Length]);
        Assert.All(request[expected.Length..], b => Assert.Equal((byte)0, b));
        Assert.Equal(new byte[] { 0, 2, 0x41, 0 }, frames.Accept([0, 0x35, 0, 4, 0, 0, 2, 0x41, 0]));
    }

    [Fact]
    public void TaggedFragmentsUseLittleEndianSizeAndRepeatTheTag()
    {
        var frames = new LyLinkFrames(0xff, Tag);
        var packets = frames.Encode(Enumerable.Range(0, 259).Select(i => (byte)i).ToArray()).ToArray();
        Assert.Equal(5, packets.Length);
        Assert.Equal(new byte[] { 0, 0xff, 0, 3, 0x81, 0x10, 2, 3, 4, 5, 6, 7, 0xf0, 0 }, packets[0][..14]);
        Assert.Equal((byte)51, packets[0][^1]);
        Assert.Equal(new byte[] { 0, 0xff, 1, 3, 0x81, 0x10, 2, 3, 4, 5, 6, 7, 0xf0, 52 }, packets[1][..14]);
        Assert.Equal((byte)2, packets[^1][^2]);
        Assert.Equal((byte)0, packets[^1][^1]);
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 52)]
    public void ReassemblesEveryPacketSizeAndIgnoresOtherReaders(bool tagged, int stride)
    {
        byte[] tag = tagged ? Tag : [];
        for (int n = 1; n <= 512; n++)
        {
            var frames = new LyLinkFrames(17, tag);
            var data = Enumerable.Range(0, n).Select(i => (byte)(i * 3 + 1)).ToArray();
            var reports = frames.Encode(data).ToArray();
            Assert.Equal((n + stride - 1) / stride, reports.Length);
            foreach (var report in reports)
            {
                Assert.Equal(65, report.Length);
                var other = report.ToArray();
                other[1]++;
                Assert.Null(frames.Accept(other));
                other[1]--;
                other[4] ^= 0x80;
                Assert.Null(frames.Accept(other));
                if (tagged)
                {
                    other[4] ^= 0x80;
                    other[12]++;
                    Assert.Null(frames.Accept(other));
                }
                var reply = frames.Accept(report);
                if (report == reports[^1]) Assert.Equal(data, reply);
                else Assert.Null(reply);
            }
        }
    }

    [Fact]
    public void DetectsShortCorruptOrDiscontinuousPackets()
    {
        var frames = new LyLinkFrames(17, []);
        Assert.Throws<ArgumentOutOfRangeException>(() => frames.Encode([]).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => frames.Encode(new byte[513]).ToArray());
        Assert.Throws<InvalidDataException>(() => frames.Accept([0, 17, 0, 0]));
        Assert.Throws<InvalidDataException>(() => frames.Accept([0, 17, 0, 0, 0]));
        Assert.Throws<InvalidDataException>(() => frames.Accept([0, 17, 0, 1, 2]));
        Assert.Throws<InvalidDataException>(() => new LyLinkFrames(17, Tag).Accept([0, 17, 0, 1, 0x80]));
        var reports = frames.Encode(new byte[63]).ToArray();
        Assert.Throws<InvalidDataException>(() => frames.Accept(reports[1]));
        Assert.Null(frames.Accept(reports[0]));
        Assert.Throws<InvalidDataException>(() => frames.Accept(reports[0]));
        Assert.Throws<InvalidDataException>(() => frames.Accept([0, 17, 1, 62, 0, 1, 2]));
        Assert.Throws<InvalidDataException>(() => frames.Accept([0, 17, 1, 63, 0, 1, 2]));
    }
}
