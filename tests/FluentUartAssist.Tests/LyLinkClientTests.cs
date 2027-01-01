using System.Buffers.Binary;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

// Script exact wire transactions. Unexpected retries, background SWD or power writes fail the test.
public class LyLinkClientTests
{
    [Theory]
    [InlineData(1500u)]
    [InlineData(1400u)]
    public void AcknowledgementDoesNotProveChargeWasCleared(uint remaining)
    {
        var script = new Script((Query, Meter(charge: 1500)), ([0x80, 0x46, 6, 0, 0], [0x80, 0, 1]),
            (Query, Meter(charge: remaining)));
        Assert.Throws<InvalidOperationException>(() => new LyLinkClient(script.Exchange)
            .Apply(LyLinkControl.ClearCharge, 0, Powered with { ChargeMah = 1.5 }));
        script.Complete();
    }

    private static readonly byte[] Query = [0x80, 0x45];
    private static readonly byte[] Head = [0x80, 0x4f, 60, 0x4d, 0x32, 0, 0, 0, 0, 0];
    private static readonly byte[] Identify = [0x80, 0x77, .. "LYJ1"u8];
    private static readonly LyLinkMeter Powered = new(true, true, false, 3.31625, -.075, .248, 600, 50, .1, .015);

    private sealed class Script(params (byte[] Command, byte[] Reply)[] packets)
    {
        private int _next;
        public byte[] Exchange(byte[] command)
        {
            Assert.True(_next < packets.Length, "Unexpected command " + Convert.ToHexString(command));
            var packet = packets[_next++];
            Assert.Equal(packet.Command, command);
            return packet.Reply;
        }
        public void Complete() => Assert.Equal(packets.Length, _next);
    }

    private static byte[] Meter(byte flags = 1, ushort limit = 600, ushort rate = 50, uint charge = 15)
    {
        var data = new byte[28];
        data[0] = 0x80;
        data[2] = 1;
        data[3] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 3316250);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), -75);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 248);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), limit);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(18), rate);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), charge);
        return data;
    }

    [Fact]
    public void ReadsProbeIdentityAndOnlyQueriesSwdOnExplicitRequest()
    {
        var target = new byte[52];
        target[0] = 0x80;
        target[3] = 1;
        "STM32F407VG\0padding"u8.CopyTo(target.AsSpan(20));
        var script = new Script(
            ([0, 2], [0, 10, .. "CMSIS-DAP\0"u8]),
            ([0, 9], [0, 7, .. "1.4.93\0"u8, 0xff]),
            (Query, Meter()),
            (Identify, [0x80, 0xfe]),
            (Identify, target),
            (Identify, target[..20]),
            (Identify, [0x80, .. new byte[19]]));
        var client = new LyLinkClient(script.Exchange);
        Assert.Equal("CMSIS-DAP", client.Product);
        Assert.Equal("1.4.93", client.Firmware);
        Assert.Equal(Powered, client.ReadMeter());
        Assert.Throws<InvalidOperationException>(() => client.IdentifyTarget());
        Assert.Equal("STM32F407VG", client.IdentifyTarget());
        Assert.Equal("Cortex-M", client.IdentifyTarget());
        Assert.Equal("未识别到目标", client.IdentifyTarget());
        script.Complete();
    }

    [Fact]
    public void MissingFieldsOnOlderFirmwareAreNotReportedAsZero()
    {
        var script = new Script((Query, Meter(2)[..16]), (Query, Meter()[..18]), (Query, [0x80, .. new byte[15]]));
        var client = new LyLinkClient(script.Exchange);
        var basic = client.ReadMeter();
        Assert.Equal(Powered with { Powered = false, Tripped = true, LimitMa = null, RateHz = null, PeakMa = null, ChargeMah = null }, basic);
        Assert.Equal(Powered with { RateHz = null, PeakMa = null, ChargeMah = null }, client.ReadMeter());
        Assert.False(client.ReadMeter().Present);
        script.Complete();
    }

    [Fact]
    public void InvalidIdentityMeterAndTargetRepliesAreRejected()
    {
        var script = new Script(
            ([0, 9], [0, 4, 1]), (Query, [0]), (Query, [0x81, 0]), (Query, Meter()[..15]),
            (Query, [0x80, 0xff]), (Identify, [0x80, .. new byte[18]]));
        var client = new LyLinkClient(script.Exchange);
        Assert.Throws<InvalidDataException>(() => client.Firmware);
        Assert.Throws<InvalidDataException>(() => client.ReadMeter());
        Assert.Throws<InvalidDataException>(() => client.ReadMeter());
        Assert.Throws<InvalidDataException>(() => client.ReadMeter());
        Assert.Throws<NotSupportedException>(() => client.ReadMeter());
        Assert.Throws<InvalidDataException>(() => client.IdentifyTarget());
        script.Complete();
    }

    [Fact]
    public void M2PreservesZeroCursorAndMasksPinBitsFromDeviceIntervals()
    {
        var script = new Script(
            (Head, [0x80, 0, 1, 1, 0, 1, 50, 0, .. "M2"u8, 0, 0, 0, 0, 0, 0, 0, 0]),
            ([0x80, 0x4f, 60, 0x4d, 0x32, 1, 0, 0, 0, 0],
             [0x80, 0, 1, 1, 2, 1, 50, 0,
              0x90, 0xa1, 0xee, 0x0c, 0x12, 0xfd, 0xff, 0xff,
              0x91, 0x51, 0xe4, 0x0c, 0xe8, 3, 0, 0,
              .. "M2"u8, 0x78, 0x56, 0x34, 0xf2, 2, 1, 0, 0]),
            ([0x80, 0x4f, 60, 0x4d, 0x32, 1, 0x78, 0x56, 0x34, 0xf2], [0x80, 0, 1, 1, 0, 1, 50, 0]));
        var client = new LyLinkClient(script.Exchange);
        var first = client.ReadBatch(null);
        Assert.Equal(0u, first.Cursor);
        Assert.Empty(first.Samples);
        var next = client.ReadBatch(first.Cursor);
        Assert.Equal(0xf2345678u, next.Cursor);
        Assert.Equal(258u, next.Dropped);
        Assert.Equal(50, next.RateHz);
        Assert.Collection(next.Samples, s =>
        {
            Assert.Equal(.020, s.Seconds, 9);
            Assert.Equal(3.310, s.Volts, 6);
            Assert.Equal(-.750, s.Milliamps, 6);
            Assert.Equal(2.4825, s.Milliwatts, 6);
        }, s =>
        {
            Assert.Equal(.02005, s.Seconds, 9);
            Assert.Equal(1, s.Milliamps);
        });
        Assert.Null(client.ReadBatch(next.Cursor).Cursor);
        script.Complete();
    }

    [Fact]
    public void LegacyBatchesHaveNoCursorAndUseFullSixteenBitIntervals()
    {
        var script = new Script((Head, [0x80, 0, 1, 1, 1, 0, 20, 0, 0x88, 0x13, 0xe4, 0x0c, 75, 0, 0, 0]));
        var batch = new LyLinkClient(script.Exchange).ReadBatch(null);
        Assert.Null(batch.Cursor);
        Assert.Equal(0u, batch.Dropped);
        var sample = Assert.Single(batch.Samples);
        Assert.Equal(.050, sample.Seconds, 9);
        Assert.Equal(.075, sample.Milliamps, 6);
        script.Complete();
    }

    [Fact]
    public void RejectsMissingSensorUnknownFormatsAndTruncatedSamplesOrCursor()
    {
        var script = new Script(
            (Head, [0x80, 0, 0, 0, 0, 0, 50, 0]),
            (Head, [0x80, 0, 1, 0, 0, 2, 50, 0]),
            (Head, [0x80, 0, 1, 0, 1, 0, 50, 0, .. new byte[7]]),
            (Head, [0x80, 0, 1, 0, 61, 0, 50, 0, .. new byte[488]]),
            (Head, [0x80, 0, 1, 0, 0, 1, 50, 0, .. "M2"u8, .. new byte[7]]));
        var client = new LyLinkClient(script.Exchange);
        Assert.Throws<NotSupportedException>(() => client.ReadBatch(null));
        Assert.Throws<NotSupportedException>(() => client.ReadBatch(null));
        Assert.Throws<InvalidDataException>(() => client.ReadBatch(null));
        Assert.Throws<InvalidDataException>(() => client.ReadBatch(null));
        Assert.Throws<InvalidDataException>(() => client.ReadBatch(null));
        script.Complete();
    }

    [Fact]
    public void UnsafeRequestsFailBeforeAnyTransportCall()
    {
        var client = new LyLinkClient(_ => throw new Exception("Unexpected device access"));
        void Reject(LyLinkControl command, int value, LyLinkMeter? expected = null) =>
            Assert.Throws<ArgumentOutOfRangeException>(() => client.Apply(command, value, expected ?? Powered));
        Reject(LyLinkControl.Limit, 0);
        Reject(LyLinkControl.Limit, 801);
        Reject(LyLinkControl.Rate, 19);
        Reject(LyLinkControl.Rate, 1001);
        Reject(LyLinkControl.Limit, 600, Powered with { LimitMa = null });
        Reject(LyLinkControl.Rate, 50, Powered with { RateHz = null });
        Reject(LyLinkControl.ClearCharge, 0, Powered with { ChargeMah = null });
        Reject(LyLinkControl.On, 0);
        Reject(LyLinkControl.On, 0, Powered with { Powered = false, Tripped = true });
        Reject(LyLinkControl.Off, 0, Powered with { Powered = false });
        Reject(LyLinkControl.Off, 0, Powered with { Present = false });
        Reject(LyLinkControl.Off, 1);
        Reject(LyLinkControl.Restore, 0);
        Reject((LyLinkControl)4, 0);
        Reject((LyLinkControl)7, 0);
    }

    [Theory]
    [InlineData(LyLinkControl.Limit, 1, 2, 1, 0)]
    [InlineData(LyLinkControl.Limit, 800, 2, 32, 3)]
    [InlineData(LyLinkControl.Rate, 20, 5, 20, 0)]
    [InlineData(LyLinkControl.Rate, 1000, 5, 232, 3)]
    public void ExactBoundsAreWrittenOnlyBetweenStatusReads(LyLinkControl command, int value, byte op, byte lo, byte hi)
    {
        var reply = command == LyLinkControl.Limit ? Meter(limit: (ushort)value) : Meter(rate: (ushort)value);
        var script = new Script((Query, Meter()), ([0x80, 0x46, op, lo, hi], [0x80, 0, 1]), (Query, reply));
        var after = new LyLinkClient(script.Exchange).Apply(command, value, Powered);
        Assert.Equal(value, command == LyLinkControl.Limit ? after.LimitMa : after.RateHz);
        script.Complete();
    }

    [Fact]
    public void PowerAndProtectionOperationsCheckTheActualResult()
    {
        var script = new Script(
            (Query, Meter()), ([0x80, 0x46, 0, 0, 0], [0x80, 0, 1]), (Query, Meter(0)),
            (Query, Meter(0)), ([0x80, 0x46, 1, 0, 0], [0x80, 0, 1]), (Query, Meter()),
            (Query, Meter(2)), ([0x80, 0x46, 3, 0, 0], [0x80, 0, 1]), (Query, Meter()),
            (Query, Meter()), ([0x80, 0x46, 6, 0, 0], [0x80, 0, 1]), (Query, Meter(charge: 0)));
        var client = new LyLinkClient(script.Exchange);
        var off = client.Apply(LyLinkControl.Off, 0, Powered);
        Assert.False(off.Powered);
        Assert.True(client.Apply(LyLinkControl.On, 0, off).Powered);
        Assert.False(client.Apply(LyLinkControl.Restore, 0, off with { Tripped = true }).Tripped);
        Assert.Equal(0d, client.Apply(LyLinkControl.ClearCharge, 0, Powered).ChargeMah);
        script.Complete();
    }

    [Fact]
    public void ConcurrentChangesPreventWritesAndMissingAcknowledgementNeverRetries()
    {
        var script = new Script(
            (Query, Meter(2)), (Query, Meter(limit: 400)), (Query, Meter(rate: 100)), (Query, [0x80, .. new byte[15]]),
            (Query, Meter()), ([0x80, 0x46, 0, 0, 0], [0x80, 0, 0]),
            (Query, Meter()), ([0x80, 0x46, 0, 0, 0], [0x80, 0, 1]), (Query, Meter()));
        var client = new LyLinkClient(script.Exchange);
        for (int i = 0; i < 6; i++)
            Assert.Throws<InvalidOperationException>(() => client.Apply(LyLinkControl.Off, 0, Powered));
        script.Complete();
    }
}
