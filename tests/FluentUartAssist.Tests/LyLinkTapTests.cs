using System.Buffers.Binary;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkTapTests
{
    private static readonly byte[] FirstRead = [0x80, 0x15, 0x90, 0, 0, 0, 0];

    private static byte[] Reply(byte[] data, byte flags = 0, uint? cursor = null, uint dropped = 0)
    {
        byte[] frame = [0x80, 0, (byte)data.Length, (byte)(data.Length >> 8), 0x00, 0xc2, 1, 0, flags, .. data];
        if (!cursor.HasValue) return frame;
        byte[] trailer = [.. "T2"u8, .. new byte[8]];
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(2), cursor.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(6), dropped);
        return [.. frame, .. trailer];
    }

    [Fact]
    public void LegacyUartReadsPreserveBinaryDataWithoutRequestingAClearOrOpeningAChannel()
    {
        byte[] data = [0, 0xff, .. "T2"u8, 0x0d, 0x0a];
        var client = new LyLinkClient(request =>
        {
            Assert.Equal(FirstRead, request);
            return Reply(data, flags: 0x0a);
        });
        var frame = client.ReadTap(null);
        Assert.Equal(data, frame.Data);
        Assert.Equal(115200u, frame.BaudRate);
        Assert.False(frame.Rtt);
        Assert.True(frame.AutoBaud);
        Assert.False(frame.Syncing);
        Assert.True(frame.LineError);
        Assert.Null(frame.Cursor);
        Assert.Equal(0u, frame.Dropped);
    }

    [Fact]
    public void T2UsesTheReportedCursorAcrossWrapAndCountsLossEvenOnAnEmptyRead()
    {
        int step = 0;
        byte[] payload = Enumerable.Range(0, 480).Select(i => (byte)i).ToArray();
        var client = new LyLinkClient(request =>
        {
            if (step++ == 0)
            {
                Assert.Equal(FirstRead, request);
                return Reply([], flags: 5, cursor: 0xf2345678, dropped: 0x10203040);
            }
            if (step == 2)
            {
                Assert.Equal(new byte[] { 0x80, 0x15, 0xd0, 0x78, 0x56, 0x34, 0xf2 }, request);
                return Reply([], cursor: 0);
            }
            Assert.Equal(new byte[] { 0x80, 0x15, 0xd0, 0, 0, 0, 0 }, request);
            return Reply(payload, cursor: 480);
        });
        var first = client.ReadTap(null);
        Assert.True(first.Rtt);
        Assert.False(first.AutoBaud);
        Assert.True(first.Syncing);
        Assert.False(first.LineError);
        Assert.Empty(first.Data);
        Assert.Equal(0x10203040u, first.Dropped);
        var wrapped = client.ReadTap(first.Cursor);
        Assert.Equal(0u, wrapped.Cursor);
        var third = client.ReadTap(wrapped.Cursor);
        Assert.Equal(payload, third.Data);
        Assert.Equal(480u, third.Cursor);
        Assert.Equal(3, step);
    }

    [Fact]
    public void PackedT2ExpandsOverlappingMatchesAndReadsMetadataAfterTheWireBytes()
    {
        // Two literals, eight bytes copied from distance two, then two more literals.
        byte[] packed = [12, 0, 0x04, 65, 66, 0x01, 0x14, 0, 255];
        var client = new LyLinkClient(_ => Reply(packed, flags: 0x81, cursor: 21, dropped: 4));
        var frame = client.ReadTap(null);
        byte[] expected = [.. "ABABABABAB"u8, 0, 255];
        Assert.Equal(expected, frame.Data);
        Assert.True(frame.Rtt);
        Assert.Equal(21u, frame.Cursor);
        Assert.Equal(4u, frame.Dropped);
    }

    [Fact]
    public void PackedT2AllowsMaximumOutputAndDistanceAcrossMaskBoundaries()
    {
        // One literal, 21 matches of length 66, then length 53 at distance 1024.
        var packed = new List<byte> { 0xa0, 0x05, 0xfe, 0x55 };
        for (int i = 0; i < 21; i++)
        {
            if (i == 7) packed.Add(0xff);
            if (i == 15) packed.Add(0x7f);
            packed.AddRange([0, 0xfc]);
        }
        packed.AddRange([0xff, 0xcb]);
        var client = new LyLinkClient(_ => Reply(packed.ToArray(), flags: 0x80, cursor: 1440));
        var frame = client.ReadTap(null);
        Assert.Equal(Enumerable.Repeat((byte)0x55, 1440), frame.Data);
    }

    [Fact]
    public void PackedT2Accepts480WireBytesAndRejects481EvenIfTheBlockWouldDecode()
    {
        // 424 tokens including one three-byte match, then 425 all-literal tokens.
        byte[] full = [0xaa, 1, 2, .. new byte[477]];
        byte[] tooBig = [0xa9, 1, .. new byte[479]];
        var client = new LyLinkClient(_ => Reply(full, flags: 0x80, cursor: 426));
        Assert.Equal(new byte[426], client.ReadTap(null).Data);
        var invalid = new LyLinkClient(_ => Reply(tooBig, flags: 0x80, cursor: 425));
        Assert.Throws<InvalidDataException>(() => invalid.ReadTap(null));
    }

    [Fact]
    public void RejectsTruncatedPayloadsInvalidTrailersAndMissingRequiredCursors()
    {
        byte[] valid = Reply([1, 2], cursor: 5);
        byte[] wrongTag = valid.ToArray();
        wrongTag[11] = (byte)'M';
        byte[][] malformed =
        [
            Reply([])[..8], Reply([1, 2])[..^1], wrongTag, [.. valid, 0],
            Reply([1, 0, 0, 65], flags: 0x80), Reply(new byte[504])
        ];
        foreach (var packet in malformed)
            Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => packet).ReadTap(null));
        for (int size = 1; size < 10; size++)
            Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => valid[..(11 + size)]).ReadTap(null));
        Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => Reply([])).ReadTap(0));
    }

    public static TheoryData<byte[]> InvalidPackedBlocks => new()
    {
        new byte[] { 1, 0 },                                     // Missing first mask
        new byte[] { 0, 0, 0 },                                  // Empty output
        new byte[] { 0xa1, 5, 0 },                               // More than 1440 decoded bytes
        new byte[] { 9, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 },          // Missing second mask
        new byte[] { 1, 0, 0 },                                  // Missing literal
        new byte[] { 4, 0, 2, 65, 0 },                           // Truncated reference
        new byte[] { 4, 0, 2, 65, 1, 0 },                        // Before dictionary start
        new byte[] { 3, 0, 2, 65, 0, 0 },                        // Exceeds declared output
        new byte[] { 1, 0, 0, 65, 66 }                           // Trailing bytes
    };

    [Theory]
    [MemberData(nameof(InvalidPackedBlocks))]
    public void CorruptBlocksNeverYieldPartialData(byte[] block)
    {
        var client = new LyLinkClient(_ => Reply(block, flags: 0x80, cursor: 42));
        Assert.Throws<InvalidDataException>(() => client.ReadTap(null));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(256, 0)]
    [InlineData(256, 123)]
    [InlineData(256, 256)]
    public void SendAcknowledgesOnlyTheReportedBytesWithoutRetry(int length, int sent)
    {
        byte[] data = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        int writes = 0;
        var client = new LyLinkClient(request =>
        {
            writes++;
            byte[] expected = length == 1 ? [0x80, 0x16, 1, 0, 0] : [0x80, 0x16, 0, 1, .. data];
            Assert.Equal(expected, request);
            return [0x80, 0, (byte)sent, (byte)(sent >> 8)];
        });
        Assert.Equal(sent, client.SendTap(data));
        Assert.Equal(1, writes);
    }

    [Fact]
    public void InvalidSendSizesNeverReachTheProbe()
    {
        var client = new LyLinkClient(_ => throw new InvalidOperationException());
        Assert.Throws<ArgumentNullException>(() => client.SendTap(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.SendTap([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.SendTap(new byte[257]));
    }

    [Fact]
    public void LostTruncatedAndImpossibleAcknowledgementsAreNotRetried()
    {
        int writes = 0;
        var client = new LyLinkClient(_ => ++writes switch
        {
            1 => throw new TimeoutException(),
            2 => [0x80, 0, 1],
            _ => [0x80, 0, 2, 0]
        });
        Assert.Throws<TimeoutException>(() => client.SendTap([0x41]));
        Assert.Throws<InvalidDataException>(() => client.SendTap([0x42]));
        Assert.Throws<InvalidDataException>(() => client.SendTap([0x43]));
        Assert.Equal(3, writes);
    }
}
