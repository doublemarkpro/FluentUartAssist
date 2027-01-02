using System.Buffers.Binary;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LyLinkBusTests
{
    [Fact]
    public void I2cScanUsesLittleEndianAndSortsUniqueAddresses()
    {
        var client = new LyLinkClient(command =>
        {
            Assert.Equal(new byte[] { 0x80, 0x40, 0x90, 1 }, command);
            return [0x80, 0, 3, 0x77, 0x08, 0x45];
        });
        Assert.Equal(new byte[] { 0x08, 0x45, 0x77 }, LyLinkBusRequest.Scan(400).Execute(client));
        Assert.Empty(new LyLinkClient(_ => [0x80, 0, 0]).I2cScan());
    }

    [Theory]
    [InlineData("800001")]
    [InlineData("80000107")]
    [InlineData("80000178")]
    [InlineData("8000024848")]
    [InlineData("8000014850")]
    public void I2cScanRejectsMalformedMatrix(string hex) =>
        Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => Convert.FromHexString(hex)).I2cScan());

    [Theory]
    [InlineData(0, false, "")]
    [InlineData(1, false, "4B")]
    [InlineData(2, false, "004B")]
    [InlineData(2, true, "4B00")]
    public void CombinedReadUsesOnlyOneTransaction(int width, bool little, string prefix)
    {
        int calls = 0;
        var client = new LyLinkClient(command =>
        {
            calls++;
            Assert.Equal($"804168009001{width:X2}000001" + prefix, Convert.ToHexString(command));
            return [0x80, 0, 0, 0, 1, .. Enumerable.Range(0, 256).Select(i => (byte)i)];
        });
        var request = LyLinkBusRequest.I2c("0x68", 400, "0x4B", width, little, 256);
        Assert.Equal(255, request.Execute(client)[^1]);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RegisterWritePreservesAddressOrderAndUsesTheConfirmedBytes()
    {
        var request = LyLinkBusRequest.I2c("50", 10, "a211", 2, true, 0, "FA 00\n45");
        request.Tx[0] = 0;
        var client = new LyLinkClient(command =>
        {
            Assert.Equal("804150000A000500000011A2FA0045", Convert.ToHexString(command));
            return [0x80, 0, 0, 0, 0];
        });
        Assert.Empty(request.Execute(client));
        Assert.Equal("11 A2 FA 00 45", request.TxHex);
    }

    [Theory]
    [InlineData(1, "ADDR NACK")]
    [InlineData(2, "DATA NACK")]
    [InlineData(3, "总线错误")]
    [InlineData(255, "0xFF")]
    public void DeviceErrorsAreDistinctFromTimeout(byte code, string text)
    {
        int calls = 0;
        var client = new LyLinkClient(_ => { calls++; return [0x80, 0, code, 0, 0]; });
        var error = Assert.Throws<LyLinkI2cException>(() => client.I2cTransfer(0x48, [0], 1));
        Assert.Equal(code, error.Status);
        Assert.Contains(text, error.Message);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("8000000100")]
    [InlineData("800000000011")]
    [InlineData("8000000000")]
    [InlineData("80000002001122")]
    public void MalformedI2cReplyNeverProducesPartialResult(string hex) =>
        Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => Convert.FromHexString(hex)).I2cTransfer(0x48, [], 1));

    [Theory]
    [InlineData(0, false, 50, 1)]
    [InlineData(1, true, 4000, 260)]
    [InlineData(2, false, 1000, 256)]
    [InlineData(3, true, 4000, 505)]
    public void SpiIsFullDuplexOnePacketIncludingPagePrograms(int mode, bool noCs, int khz, int count)
    {
        int calls = 0;
        byte[] tx = Enumerable.Range(0, count).Select(i => (byte)i).ToArray();
        byte[] expected = tx.Reverse().ToArray();
        var client = new LyLinkClient(command =>
        {
            calls++;
            Assert.Equal(0x80, command[0]);
            Assert.Equal(0x42, command[1]);
            Assert.Equal(mode | (noCs ? 8 : 0), command[2]);
            Assert.Equal(khz, BinaryPrimitives.ReadUInt16LittleEndian(command.AsSpan(3)));
            Assert.Equal(count, BinaryPrimitives.ReadUInt16LittleEndian(command.AsSpan(5)));
            Assert.Equal(tx, command[7..]);
            return [0x80, 0, (byte)count, (byte)(count >> 8), .. expected];
        });
        Assert.Equal(expected, client.SpiTransfer(tx, mode, khz, noCs));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("8000")]
    [InlineData("80000200AA")]
    [InlineData("80000100AA")]
    [InlineData("80000200AABBCC")]
    [InlineData("80000300AABBCC")]
    public void SpiRejectsShortOverlongOrMismatchedReply(string hex) =>
        Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => Convert.FromHexString(hex)).SpiTransfer([1, 2]));

    [Fact]
    public void RejectsInvalidRequestsWithoutOpeningAnyBus()
    {
        var client = new LyLinkClient(_ => throw new InvalidOperationException());
        Assert.ThrowsAny<ArgumentException>(() => client.I2cTransfer(0x78, [0]));
        Assert.ThrowsAny<ArgumentException>(() => client.I2cTransfer(0x07, [0]));
        Assert.ThrowsAny<ArgumentException>(() => client.I2cTransfer(0x48, [], 257));
        Assert.ThrowsAny<ArgumentException>(() => client.I2cTransfer(0x48, []));
        Assert.ThrowsAny<ArgumentException>(() => client.I2cTransfer(0x48, new byte[257]));
        Assert.ThrowsAny<ArgumentException>(() => client.I2cScan(401));
        Assert.ThrowsAny<ArgumentException>(() => client.SpiTransfer([]));
        Assert.ThrowsAny<ArgumentException>(() => client.SpiTransfer(new byte[506]));
        Assert.ThrowsAny<ArgumentException>(() => client.SpiTransfer([0], mode: 4));
        Assert.ThrowsAny<ArgumentException>(() => client.SpiTransfer([0], khz: 49));
        Assert.ThrowsAny<ArgumentException>(() => client.SpiTransfer([0], khz: 4001));
        Assert.ThrowsAny<ArgumentException>(() => LyLinkBusRequest.I2c("50", 100, "100", 1, false, 2));
        Assert.ThrowsAny<ArgumentException>(() => LyLinkBusRequest.I2c("50", 100, "10", 1, false, 0));
        Assert.ThrowsAny<ArgumentException>(() => LyLinkBusRequest.I2c("50", 100, "10", 1, false, 0, "F"));
        Assert.ThrowsAny<ArgumentException>(() => LyLinkBusRequest.Spi("xx FF", 0, 100, false));
        Assert.ThrowsAny<ArgumentException>(() => LyLinkBusRequest.Spi("FF", 0, 100, false, 505));
        Assert.ThrowsAny<ArgumentException>(() => LyLinkBusRequest.Spi("FF", 0, 100, false, 1, "100"));
    }

    [Fact]
    public async Task PollStopsOnCancellationEvenWhenPressedDuringTransfer()
    {
        using var stop = new CancellationTokenSource();
        int issued = 0;
        var client = new LyLinkClient(_ =>
        {
            if (++issued == 2) stop.Cancel();
            return [0x80, 0, 0, 1, 0, (byte)issued];
        });
        var rows = new List<LyLinkBusEntry>();
        await LyLinkBusRequest.I2c("48", 100, "0", 1, false, 1).RunAsync(client, "设备", 50, rows.Add, stop.Token);
        Assert.Equal(2, issued);
        Assert.Equal(2, rows.Count);
        Assert.Equal("02", rows[^1].RxHex);
    }

    [Fact]
    public async Task CancelledBeforeExchangeAndChangedRouteBlockTransfer()
    {
        var client = new LyLinkClient(_ => throw new Exception("must never send"));
        var cmd = LyLinkBusRequest.I2c("48", 100, "0", 1, false, 1);
        var rows = new List<LyLinkBusEntry>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmd.RunAsync(client, "设备", 50, rows.Add, new(true)));
        Assert.Empty(rows);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cmd.RunAsync(client, "设备", 50, rows.Add, default, () => throw new InvalidOperationException("链路已变化")));
        Assert.Equal("链路已变化", Assert.Single(rows).Error);
    }

    [Fact]
    public async Task WritesAreNeverPolledAndFailedReadsAreNotRetried()
    {
        int calls = 0;
        var client = new LyLinkClient(_ => { calls++; throw new TimeoutException("设备离线"); });
        var rows = new List<LyLinkBusEntry>();
        var write = LyLinkBusRequest.I2c("48", 100, "0", 1, false, 0, "AA");
        var read = LyLinkBusRequest.I2c("48", 100, "0", 1, false, 1);
        await Assert.ThrowsAsync<ArgumentException>(() => write.RunAsync(client, "", 100, rows.Add, default));
        await Assert.ThrowsAsync<TimeoutException>(() => read.RunAsync(client, "测试", 50, rows.Add, default));
        Assert.Contains("响应超时", Assert.Single(rows).Error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SimulatedMemoryAndSensorUseSamePacketCodec()
    {
        var c = new LyLinkBusSimulation().Client;
        Assert.Equal(new byte[] { 0x48, 0x50, 0x68 }, c.I2cScan());
        Assert.Equal(new byte[] { 0x19, 0x80 }, c.I2cTransfer(0x48, [0], 2));
        Assert.Equal(new byte[] { 0x68 }, c.I2cTransfer(0x68, [0x75], 1));
        Assert.Equal("FluentBench"u8.ToArray(), c.I2cTransfer(0x50, [0, 0], 11));
        c.I2cTransfer(0x50, [0xFF, 0xFF, 0xA0, 0xB1]);
        Assert.Equal(new byte[] { 0xA0, 0xB1 }, c.I2cTransfer(0x50, [0xFF, 0xFF], 2));
        Assert.Equal(1, Assert.Throws<LyLinkI2cException>(() => c.I2cTransfer(0x40, [0], 1)).Status);
        Assert.Equal(2, Assert.Throws<LyLinkI2cException>(() => c.I2cTransfer(0x50, [0], 1)).Status);
    }

    [Fact]
    public void TemplatesOnlyBuildPacketsAndPreserveDummyBytesDuringRoundTrip()
    {
        var c = new LyLinkBusSimulation().Client;
        foreach (var template in LyLinkSpiTemplate.Presets)
        {
            var restored = LyLinkSpiTemplate.FromJson(template.ToJson());
            Assert.Equal(template, restored);
            Assert.Equal(template.Request().Tx, restored.Request().Tx);
        }
        var command = LyLinkSpiTemplate.Presets[0].Request();
        Assert.Equal("9F FF FF FF", command.TxHex);
        Assert.Equal("00EF4018", Convert.ToHexString(command.Execute(c)));
        Assert.Equal("SFDP"u8.ToArray(), LyLinkSpiTemplate.Presets[4].Request().Execute(c)[5..9]);
        Assert.Equal("55 AA A5 A5", LyLinkBusRequest.Spi("55 aa", 3, 100, true, 2, "A5").TxHex);
        Assert.Throws<ArgumentException>(() => LyLinkSpiTemplate.FromJson("""{"Name":"broken","Tx":"not hex"}"""));
        Assert.Throws<InvalidDataException>(() => LyLinkSpiTemplate.FromJson(new string('X', 16385)));
    }

    [Fact]
    public void HistoryCsvQuotesUntrustedFieldsAndExportsBothDirections()
    {
        var command = LyLinkBusRequest.Spi("aa bb", 2, 1000, false);
        var row = new LyLinkBusEntry(DateTimeOffset.UnixEpoch, "=sum(1,2)", command, [0x12, 0x34], TimeSpan.Zero, "");
        string csv = LyLinkBusEntry.Csv([row]);
        Assert.Contains("\"'=sum(1,2)\"", csv);
        Assert.Contains("\"AA BB\"", csv);
        Assert.Contains("\"12 34\"", csv);
    }
}
