using System.Buffers.Binary;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkLogicTests
{
    static byte[] Ack(int rate = 2_000_000, int count = 1024, byte err = 0)
    {
        byte[] bytes = [0x80, 0, err, 2, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), count);
        return bytes;
    }

    static byte[] Status(int size = 512, int count = 1024, byte state = 5, byte encoding = 0, int trigger = 100)
    {
        var bytes = new byte[22];
        bytes[0] = 0x80;
        bytes[2] = state;
        bytes[3] = encoding;
        bytes[4] = 0x0E;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), 1_999_999);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), count);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(13), trigger);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(17), size);
        bytes[21] = 50;
        return bytes;
    }

    [Fact]
    public void CaptureRespectsActualClockAndDepthAndAdvancesByReturnedBytes()
    {
        List<byte[]> calls = [];
        var client = new LyLinkClient(command =>
        {
            calls.Add(command);
            return calls.Count switch
            {
                1 => Ack(),
                2 => Status(state: 3),
                3 => Status(),
                4 => [0x80, 0, 0xF7, 1, .. new byte[503]],
                5 => [0x80, 0, 9, 0, 0x1F, .. new byte[8]],
                6 => [0x80, 0, 0],
                _ => throw new InvalidOperationException()
            };
        });
        var output = client.CaptureLogic(new(2_000_000, 65536, 25, 3000, LyLinkLogicTrigger.Either,
            LyLinkLogicTrigger.High, LyLinkLogicTrigger.Falling, LyLinkLogicTrigger.Low));
        Assert.Equal(6, calls.Count);
        Assert.Equal(new byte[] { 0x80, 0x50, 0x80, 0x84, 0x1E, 0, 0, 0, 1, 0, 3, 4, 2, 5, 25, 0, 1, 0xB8, 0x0B, 0, 0 }, calls[0]);
        Assert.Equal(new byte[] { 0x80, 0x51 }, calls[1]);
        Assert.Equal(calls[1], calls[2]);
        Assert.Equal(new byte[] { 0x80, 0x53, 0, 0, 0, 0, 0xF8, 1 }, calls[3]);
        Assert.Equal(new byte[] { 0x80, 0x53, 0xF7, 1, 0, 0, 9, 0 }, calls[4]);
        Assert.Equal(new byte[] { 0x80, 0x52, 1 }, calls[5]);
        Assert.Equal(1_999_999, output.Wave.Rate);
        Assert.Equal(1024, output.Wave.Count);
        Assert.Equal(100, output.Wave.TriggerSample);
        Assert.Equal([1006L, 1008], output.Wave.Channel(0).Edges);
        Assert.Equal([1006L, 1007], output.Wave.Channel(1).Edges);
        Assert.Equal("Packed4", output.Encoding);
        Assert.Equal(512, output.TransferBytes);
    }

    [Fact]
    public void NoTriggerDoesNotInventMarkerAndRleCanRepresentFullBuffer()
    {
        var client = new LyLinkClient(command => command[1] switch
        {
            0x50 => Ack(count: 262144),
            0x51 => Status(size: 4, count: 262144, encoding: 1, trigger: -1),
            0x53 => [0x80, 0, 4, 0, 5, 0x80, 0x80, 0x10],
            0x52 => [0x80, 0],
            _ => throw new InvalidOperationException()
        });
        var data = client.CaptureLogic(new(Depth: 262144));
        Assert.Null(data.Wave.TriggerSample);
        Assert.Equal("RLE", data.Encoding);
        Assert.All(data.Wave.Channels, ch => Assert.Empty(ch.Edges));
        Assert.Equal(new LyLinkLogicStats(0, 100, null), LyLinkLogic.Measure(data.Wave, 2));
        Assert.Equal(new LyLinkLogicStats(0, 0, null), LyLinkLogic.Measure(data.Wave, 3));
    }

    [Fact]
    public void Packed4OddLastNibbleAndRleProduceIdenticalRuns()
    {
        var packed = LyLinkLogic.Unpack([0x11, 0x03, 0xF1], 0, 5, 100000, null);
        var runs = LyLinkLogic.Unpack([0x21, 0x13, 0x10, 0x11], 1, 5, 100000, null);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(packed.Channel(i).Edges, runs.Channel(i).Edges);
            Assert.Equal(packed.Channel(i).Initial, runs.Channel(i).Initial);
        }
        Assert.Empty(packed.Channel(3).Edges);
        Assert.Equal([3L, 4], packed.Channel(0).Edges);
    }

    [Fact]
    public void StatisticsUseRisingEdgesAndIncludeFinalPartialPulse()
    {
        var wave = LyLinkLogic.Unpack([0x10, 0x21, 0x20, 0x31, 0x20, 0x21], 1, 12, 10_000, null);
        Assert.Equal(new LyLinkLogicStats(5, 100 * 7d / 12, 20000d / 9), LyLinkLogic.Measure(wave, 0));
    }

    [Theory]
    [InlineData("00")]
    [InlineData("0000")]
    [InlineData("0080")]
    [InlineData("0080808001")]
    [InlineData("50")]
    [InlineData("20")]
    [InlineData("4011")]
    public void BrokenRunsFailInsteadOfPaddingOrTruncating(string hex) =>
        Assert.Throws<InvalidDataException>(() => LyLinkLogic.Unpack(Convert.FromHexString(hex), 1, 4, 10000, null));

    [Theory]
    [InlineData(9999, 256, 0, 100)]
    [InlineData(20000001, 256, 0, 100)]
    [InlineData(10000, 255, 0, 100)]
    [InlineData(10000, 262145, 0, 100)]
    [InlineData(10000, 256, 91, 100)]
    [InlineData(10000, 256, 0, 15001)]
    [InlineData(10000, 256, 0, 99)]
    public void InvalidRequestNeverTouchesTransport(int rate, int count, int pre, int timeout)
    {
        var client = new LyLinkClient(_ => throw new InvalidOperationException());
        Assert.Throws<ArgumentException>(() => client.CaptureLogic(new(rate, count, pre, timeout)));
    }

    [Theory]
    [InlineData(6, typeof(TimeoutException))]
    [InlineData(7, typeof(InvalidOperationException))]
    [InlineData(8, typeof(InvalidOperationException))]
    [InlineData(9, typeof(InvalidOperationException))]
    public void TerminalErrorsAlwaysRestorePins(byte state, Type expected)
    {
        List<byte> calls = [];
        var client = new LyLinkClient(command =>
        {
            calls.Add(command[1]);
            return command[1] switch { 0x50 => Ack(), 0x51 => Status(state: state), 0x52 => [0x80, 0], _ => throw new Exception() };
        });
        Assert.Throws(expected, () => client.CaptureLogic(new()));
        Assert.Equal(new byte[] { 0x50, 0x51, 0x52 }, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void InvalidPacketRestoresPinsWithoutRetry(int scenario)
    {
        List<byte> calls = [];
        var client = new LyLinkClient(command =>
        {
            calls.Add(command[1]);
            return command[1] switch
            {
                0x50 => Ack(),
                0x51 => scenario switch
                {
                    0 => Status(size: int.MaxValue),
                    1 => Status(encoding: 2),
                    2 => Status(trigger: 1024),
                    _ => Status()
                },
                0x53 => scenario switch
                {
                    3 => [0x80, 0, 0, 0],
                    4 => [0x80, 0, 2, 0, 1],
                    _ => [0x80, 0, 0xF9, 1, .. new byte[505]]
                },
                0x52 => [0x80, 0],
                _ => throw new Exception()
            };
        });
        Assert.Throws<InvalidDataException>(() => client.CaptureLogic(new(Rx: LyLinkLogicTrigger.Falling)));
        Assert.Equal(0x52, calls[^1]);
        Assert.Equal(scenario < 3 ? 3 : 4, calls.Count);
    }

    [Fact]
    public void CancellationAfterStartRestoresPinsButPreCancelledDoesNothing()
    {
        using var cancel = new CancellationTokenSource();
        List<byte> calls = [];
        var client = new LyLinkClient(command =>
        {
            calls.Add(command[1]);
            cancel.Cancel();
            return command[1] == 0x50 ? Ack() : [0x80, 0];
        });
        Assert.Throws<OperationCanceledException>(() => client.CaptureLogic(new(), token: cancel.Token));
        Assert.Throws<OperationCanceledException>(() => client.CaptureLogic(new(), token: cancel.Token));
        Assert.Equal(new byte[] { 0x50, 0x52 }, calls);
    }

    [Fact]
    public void ExplicitRejectionDoesNotStopAnExistingCapture()
    {
        int count = 0;
        var client = new LyLinkClient(_ => { count++; return Ack(err: 1); });
        Assert.Throws<InvalidOperationException>(() => client.CaptureLogic(new()));
        Assert.Equal(1, count);
    }

    [Fact]
    public void LostAcknowledgementStillRequestsRestoreAndSurfacesFailure()
    {
        List<byte> calls = [];
        var client = new LyLinkClient(command =>
        {
            calls.Add(command[1]);
            throw new TimeoutException("掉线");
        });
        var ex = Assert.Throws<IOException>(() => client.CaptureLogic(new()));
        Assert.Contains("引脚恢复", ex.Message);
        Assert.Equal(new byte[] { 0x50, 0x52 }, calls);
    }

    [Theory]
    [InlineData(LogicKind.Uart, "ch:2 4F 4B", "4F4B0D0A")]
    [InlineData(LogicKind.I2c, "0x48", "900119")]
    [InlineData(LogicKind.Spi, "MISO", "00EF4018")]
    public void ExamplesDecodeRealSignalEdgesAndRoundTripDsl(LogicKind kind, string query, string expected)
    {
        var wave = LyLinkLogic.Example(kind);
        var plan = LyLinkLogic.DefaultPlan(kind);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string FileName(string name) => Path.Combine(folder.FullName, name);
            LyLinkLogic.Save(FileName("wave.dsl"), LyLinkLogicExport.Dsl, wave);
            var copy = LyLinkLogic.Open(FileName("wave.dsl"));
            Assert.Equal(wave.TriggerSample, copy.TriggerSample);
            foreach (var ch in wave.Channels) Assert.Equal(ch.Edges, copy.Channel(ch.Id).Edges);
            var report = new LogicReport(copy, plan, []).Decode();
            Assert.Null(report.EmptyReason);
            var rows = report.Filter(0, copy.Count, -1, false, query).ToArray();
            Assert.NotEmpty(rows);
            Assert.All(rows, f => Assert.Equal(expected, Convert.ToHexString(f.Bytes)));
            Assert.All(report.Frames, f => Assert.Equal("正常", f.Status));
            LyLinkLogic.Save(FileName("frames.csv"), LyLinkLogicExport.Frames, copy, report, rows);
            Assert.Equal(rows.Length + 1, File.ReadAllLines(FileName("frames.csv")).Length);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void WaveExportsUseAllSamplesAndAbortSafely()
    {
        var wave = LyLinkLogic.Unpack([0x10, 0x32], 0, 4, 20_000_000, 2);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var csv = Path.Combine(folder.FullName, "data.csv");
            var vcd = Path.Combine(folder.FullName, "data.vcd");
            LyLinkLogic.Save(csv, LyLinkLogicExport.Samples, wave);
            var rows = File.ReadAllLines(csv);
            Assert.Equal(5, rows.Length);
            Assert.Equal("2,0.0000001,0,1,0,0,1", rows[3]);
            LyLinkLogic.Save(vcd, LyLinkLogicExport.Vcd, wave);
            Assert.Contains("#50000", File.ReadAllLines(vcd));
            Assert.Contains("#200000", File.ReadAllLines(vcd));
            Assert.Throws<OperationCanceledException>(() => LyLinkLogic.Save(csv, LyLinkLogicExport.Samples, wave, token: new(true)));
            Assert.Equal(rows, File.ReadAllLines(csv));
        }
        finally { folder.Delete(true); }
    }
}
