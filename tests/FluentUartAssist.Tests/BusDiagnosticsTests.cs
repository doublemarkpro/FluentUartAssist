using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class BusDiagnosticsTests
{
    private sealed class Device(Func<ModbusRequest, byte[]> respond) : ModbusClient
    {
        protected override Task<byte[]> ExchangeAsync(ModbusRequest cmd, byte[] body, CancellationToken token) =>
            Task.FromResult(respond(cmd));
    }

    private static async Task<BusFrame> Capture(ModbusMode mode, Func<ModbusRequest, byte[]> respond)
    {
        var cmd = new PollGroup { Count = 1 }.Read(mode);
        using var client = new Device(respond);
        var error = await Record.ExceptionAsync(() => client.ExecuteAsync(cmd, 1000));
        return BusFrame.Capture(Guid.NewGuid(), "A", "demo", cmd, client, 18, error);
    }

    [Theory]
    [InlineData(ModbusMode.Rtu, "CRC")]
    [InlineData(ModbusMode.Ascii, "LRC")]
    [InlineData(ModbusMode.Tcp, "事务 1")]
    public async Task DecodeSuccessfulResponseAndRejectWrongStation(ModbusMode mode, string marker)
    {
        var frame = await Capture(mode, c => c.Encode([1, 3, 2, 0xAA, 0x55]));
        Assert.Equal(BusResult.Success, frame.Result);
        Assert.Contains(marker, frame.Detail());
        Assert.Contains("Payload   2 B\nAA 55", frame.Detail());
        var wrong = await Capture(mode, c => c.Encode([2, 3, 2, 1, 2]));
        Assert.Equal(BusResult.Protocol, wrong.Result);
        Assert.DoesNotContain("Payload", wrong.Detail());
    }

    [Theory]
    [InlineData(ModbusMode.Rtu, BusResult.Crc)]
    [InlineData(ModbusMode.Ascii, BusResult.Lrc)]
    public async Task DistinguishChecksumFromTruncation(ModbusMode mode, BusResult result)
    {
        var bad = await Capture(mode, c =>
        {
            var bytes = c.Encode([1, 3, 2, 0, 0]);
            if (mode == ModbusMode.Ascii) bytes[^3] = (byte)'0';
            else bytes[^1] ^= 1;
            return bytes;
        });
        Assert.Equal(result, bad.Result);
        Assert.DoesNotContain("Payload", bad.Detail());
        var shortFrame = await Capture(mode, _ => [1, 3]);
        Assert.Equal(BusResult.Protocol, shortFrame.Result);
        Assert.Contains("01 03", shortFrame.Detail());
    }

    [Fact]
    public async Task ClassifyByTypeAndMeasureOnlyGoodResponses()
    {
        var stats = new BusStatistics();
        var error = await Capture(ModbusMode.Rtu, c => c.Encode([1, 0x83, 2]));
        Assert.Equal(BusResult.Exception, error.Result);
        stats.Add(error);
        stats.Add(await Capture(ModbusMode.Rtu, _ => throw new TimeoutException("deadline elapsed")));
        stats.Add(await Capture(ModbusMode.Rtu, _ => throw new IOException("非超时错误")));
        Assert.Contains("0x02", stats.Report());
        Assert.Equal(1, stats.Count(BusResult.Timeout));
        Assert.Equal(1, stats.Count(BusResult.Transport));
        var ok = await Capture(ModbusMode.Rtu, c => c.Encode([1, 3, 2, 0, 0]));
        for (int i = 1; i <= 100; i++) stats.Add(ok with { Duration = i });
        Assert.Equal(95, stats.P95);
        Assert.Equal(50.5, stats.Average);
        Assert.Equal(100, stats.Peak);
        Assert.Equal(103, stats.Requests);
        Assert.Equal(3, stats.Bad);
        Assert.Equal(51.04, stats.Busy(10000), 2);
        for (int i = 0; i < 256; i++) stats.Add(ok);
        Assert.Equal(18, stats.P95);
        Assert.Equal(100, stats.Peak);
    }

    [Fact]
    public async Task WriteConfirmationHasNoReadPayload()
    {
        using var client = new DemoModbusClient();
        var cmd = new ModbusRequest(ModbusMode.Rtu, 16, "1", "10", "100 200");
        await client.ExecuteAsync(cmd, 1000);
        var frame = BusFrame.Capture(Guid.Empty, "A", "demo", cmd, client, 10, null);
        Assert.Contains("已确认地址 10   ·   数量 2", frame.Detail());
        Assert.DoesNotContain("Payload", frame.Detail());
    }
}
