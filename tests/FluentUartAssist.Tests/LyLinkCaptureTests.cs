using System.Buffers.Binary;
using System.Globalization;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkCaptureTests
{
    [Fact]
    public void StatusOnlyModeLeavesTheSharedQueueUntouched()
    {
        var capture = new LyLinkCapture(new LyLinkClient(command =>
        {
            Assert.Equal(new byte[] { 0x80, 0x45 }, command);
            return [0x80, 0, 1, 1, .. new byte[12]];
        }), readQueue: false);
        for (int i = 0; i < 8; ++i)
        {
            var frame = capture.Poll();
            Assert.Equal("状态轮询", frame.Source);
            Assert.Single(frame.Samples);
        }
    }

    private static LyLinkCapture Capture(params (uint? Cursor, byte[] Reply)[] reads)
    {
        byte[] meter = [0x80, 0, 1, 1, .. new byte[12]];
        BinaryPrimitives.WriteUInt32LittleEndian(meter.AsSpan(4), 3_300_000);
        BinaryPrimitives.WriteInt32LittleEndian(meter.AsSpan(8), -12_500);
        int index = 0;
        return new LyLinkCapture(new LyLinkClient(command =>
        {
            if (command is [0x80, 0x45]) return meter;
            Assert.True(index < reads.Length, "Unexpected command " + Convert.ToHexString(command));
            var (cursor, reply) = reads[index++];
            byte[] expected = [0x80, 0x4f, 60, .. "M2"u8, (byte)(cursor.HasValue ? 1 : 0), 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(6), cursor ?? 0);
            Assert.Equal(expected, command);
            return reply;
        }));
    }

    // Format 0. Zero device intervals exercise the fallback to the batch rate.
    private static byte[] Batch(byte count, uint? next = null, uint dropped = 0, ushort mv = 3300, ushort ticks = 0,
        ushort rate = 100)
    {
        int end = 8 + count * 8;
        byte[] data = [0x80, 0, 1, 1, count, 0, 0, 0, .. new byte[count * 8 + (next.HasValue ? 10 : 0)]];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), rate);
        for (int i = 8; i < end; i += 8)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i), ticks);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i + 2), mv);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i + 4), 1500);
        }
        if (next.HasValue)
        {
            "M2"u8.CopyTo(data.AsSpan(end));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(end + 2), next.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(end + 6), dropped);
        }
        return data;
    }

    [Fact]
    public void SharedFifoDrainsOldFullAndPartialBatchesBeforeStartingTheTimeline()
    {
        var capture = Capture((null, Batch(60, mv: 1000)), (null, Batch(60, mv: 1100)),
            (null, Batch(3, mv: 1200)), (null, Batch(2, ticks: 1500)));
        var head = capture.Poll();
        Assert.Equal("共享队列", head.Source);
        Assert.Empty(head.Samples);
        var live = capture.Poll();
        Assert.Equal(2, live.Samples.Length);
        Assert.Equal(new LyLinkSample(0, 3.3, 1.5), live.Samples[0]);
        Assert.Equal(.015, live.Samples[1].Seconds, 9);
    }

    [Fact]
    public void M2UsesEachCursorEvenWhenZeroAndMarksTheFirstPointAfterDataLoss()
    {
        var capture = Capture((null, Batch(60, next: 0)), (0, Batch(60, next: 60)),
            (60, Batch(2, next: 65, dropped: 3)), (65, Batch(1, next: 66)));
        Assert.Empty(capture.Poll().Samples);
        var live = capture.Poll();
        Assert.Equal("独立游标", live.Source);
        Assert.Equal(3u, live.Lost);
        Assert.Equal(62, live.Samples.Length);
        Assert.Equal(.59, live.Samples[59].Seconds, 9);
        Assert.Equal(.63, live.Samples[60].Seconds, 9);
        Assert.Equal(live.Samples[60], Assert.Single(live.Samples, p => p.Gap));
        var next = capture.Poll();
        Assert.Equal(0u, next.Lost);
        Assert.Equal(.65, Assert.Single(next.Samples).Seconds, 9);
    }

    [Fact]
    public void EmptyM2BatchesReportLossImmediatelyAndMarkTheNextValidSampleOnce()
    {
        var capture = Capture((null, Batch(0, next: 0)), (0, Batch(1, next: 1)),
            (1, Batch(0, next: 3, dropped: 2)), (3, Batch(0, next: 6, dropped: 3)),
            (6, Batch(0, next: 6)), (6, Batch(2, next: 8)));
        capture.Poll();
        Assert.Equal(0d, Assert.Single(capture.Poll().Samples).Seconds);
        foreach (uint loss in new uint[] { 2, 3, 0 })
        {
            var empty = capture.Poll();
            Assert.Empty(empty.Samples);
            Assert.Equal(loss, empty.Lost);
        }
        var resumed = capture.Poll();
        Assert.Equal(0u, resumed.Lost);
        Assert.Equal(2, resumed.Samples.Length);
        Assert.Equal(.06, resumed.Samples[0].Seconds, 9);
        Assert.True(resumed.Samples[0].Gap);
        Assert.Equal(.07, resumed.Samples[1].Seconds, 9);
        Assert.False(resumed.Samples[1].Gap);
    }

    [Fact]
    public void UnusableIntervalDoesNotConsumeAGapOfUnknownDuration()
    {
        var capture = Capture((null, Batch(0, next: 0)), (0, Batch(1, next: 1)),
            (1, Batch(1, next: 4, dropped: 2, rate: 0)), (4, Batch(1, next: 5)));
        capture.Poll();
        capture.Poll();
        var skipped = capture.Poll();
        Assert.Empty(skipped.Samples);
        Assert.Equal(2u, skipped.Lost);
        var resumed = Assert.Single(capture.Poll().Samples);
        Assert.True(resumed.Gap);
        Assert.Equal(.01, resumed.Seconds, 9);
    }

    [Fact]
    public void LossOnTheSixthEmptyBatchReachesTheFirstMeterFrameOnly()
    {
        var capture = Capture((null, Batch(0, next: 0)),
            (0, Batch(0, next: 0)), (0, Batch(0, next: 0)), (0, Batch(0, next: 0)),
            (0, Batch(0, next: 0)), (0, Batch(0, next: 0)), (0, Batch(0, next: 3, dropped: 3)));
        for (int i = 0; i < 6; i++) Assert.Empty(capture.Poll().Samples);
        var fallback = capture.Poll();
        Assert.Equal("状态轮询", fallback.Source);
        Assert.Equal(3u, fallback.Lost);
        Assert.Equal(new LyLinkSample(0, 3.3, -12.5, true), Assert.Single(fallback.Samples));
        Assert.Equal(0u, capture.Poll().Lost);
    }

    [Fact]
    public void UnsupportedFollowUpReadPreservesCompletedBatchesBeforeSwitchingToMeter()
    {
        var capture = Capture((null, Batch(0, next: 0)),
            (0, Batch(60, next: 62, dropped: 2)), (62, new byte[] { 0x80, 1 }));
        capture.Poll();
        var live = capture.Poll();
        Assert.Equal(60, live.Samples.Length);
        Assert.True(live.Samples[0].Gap);
        Assert.Equal(2u, live.Lost);
        var fallback = capture.Poll();
        Assert.Equal("状态轮询", fallback.Source);
        Assert.Equal(0u, fallback.Lost);
    }

    [Fact]
    public void LostM2CursorIsAnErrorRatherThanAnImplicitSwitchToSharedData()
    {
        var capture = Capture((null, Batch(0, next: 12)), (12, Batch(1)));
        capture.Poll();
        Assert.Throws<InvalidDataException>(() => capture.Poll());
    }

    [Fact]
    public void AbsentMeterNeverRequestsBatchesOrManufacturesSamples()
    {
        var capture = new LyLinkCapture(new LyLinkClient(command =>
        {
            Assert.Equal(new byte[] { 0x80, 0x45 }, command);
            return [0x80, .. new byte[15]];
        }));
        var result = capture.Poll();
        Assert.False(result.Meter.Present);
        Assert.Empty(result.Samples);
    }

    [Fact]
    public void UnsupportedBatchesFallBackToLiveMeterWithoutRetryingTheCommand()
    {
        var capture = Capture((null, new byte[] { 0x80, 1 }));
        var first = capture.Poll();
        Assert.Equal("状态轮询", first.Source);
        Assert.Equal(new LyLinkSample(0, 3.3, -12.5), Assert.Single(first.Samples));
        Assert.Single(capture.Poll().Samples);
    }

    [Fact]
    public void SixConsecutiveEmptyReadsAfterPrimingSwitchToMeterPolling()
    {
        var capture = Capture(Enumerable.Repeat(((uint?)null, Batch(0)), 7).ToArray());
        for (int i = 0; i < 6; i++) Assert.Empty(capture.Poll().Samples);
        var fallback = capture.Poll();
        Assert.Equal("状态轮询", fallback.Source);
        Assert.Single(fallback.Samples);
    }

    [Fact]
    public void SharedFifoWithNoEndFallsBackWithoutDisplayingHistoricalReadings()
    {
        var capture = Capture(Enumerable.Repeat(((uint?)null, Batch(60, mv: 1200)), 64).ToArray());
        var result = capture.Poll();
        Assert.Equal("状态轮询", result.Source);
        Assert.Equal(new LyLinkSample(0, 3.3, -12.5), Assert.Single(result.Samples));
    }

    [Fact]
    public void HistoryRetainsTheLastMinuteAndLimitsDenseStreamsByCount()
    {
        var history = new LyLinkHistory();
        history.Append(Enumerable.Range(0, 71).Select(i => new LyLinkSample(i, 3.3, i)).ToArray());
        Assert.Equal(61, history.Points.Count);
        Assert.Equal(10d, history.Points[0].Seconds);
        Assert.Equal(60d, history.Window(10)[0].Seconds);
        history.Append(Enumerable.Range(0, 65005).Select(i => new LyLinkSample(71 + i / 2000d, 3.3, i)).ToArray());
        Assert.Equal(65000, history.Points.Count);
        Assert.Equal(5d, history.Points[0].Milliamps);
        Assert.Equal(65004d, history.Points[^1].Milliamps);
    }

    [Fact]
    public void PausePinsAnIndependentSnapshotWhileTheLiveBufferKeepsMoving()
    {
        var history = new LyLinkHistory();
        LyLinkSample[] original = [new(0, 3.3, 1), new(5, 3.3, 2)];
        history.Append(original);
        history.Pause(true);
        history.Append([new(70, 3.3, 3)]);
        Assert.True(history.Paused);
        Assert.Equal(original, history.Points);
        Assert.Equal(original[1], Assert.Single(history.Window(1)));
        history.Pause(false);
        Assert.False(history.Paused);
        Assert.Equal(70d, Assert.Single(history.Points).Seconds);
    }

    [Fact]
    public void ExportKeepsDecimalPointsSignedCurrentAndGapFlagsInCommaDecimalCultures()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = culture;
            var csv = LyLinkHistory.Export([new(0, 3.3, -1.5), new(.125, 2.5, 3.25, true)]);
            Assert.Equal("Time_s,Voltage_V,Current_mA,Power_mW,Gap\r\n" +
                "0.000000,3.300000,-1.500,4.950000,0\r\n" +
                "0.125000,2.500000,3.250,8.125000,1\r\n", csv);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
