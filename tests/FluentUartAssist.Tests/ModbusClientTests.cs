using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class ModbusClientTests
{
    private sealed class Port(byte[] reply) : ISerialDevice
    {
        private int _next = -1;
        public void Open() { }
        public void Dispose() { }
        public void Write(byte[] bytes) => _next = 0;
        public int ReadAvailable(byte[] bytes)
        {
            if (_next < 0 || _next >= reply.Length) return 0;
            bytes[0] = reply[_next++];
            return 1;
        }
    }

    [Theory]
    [InlineData(ModbusMode.Rtu)]
    [InlineData(ModbusMode.Ascii)]
    public async Task ReceivesSplitFramesThroughSerialWorker(ModbusMode mode)
    {
        var cmd = new PollGroup { Count = 2 }.Read(mode);
        var log = new TrafficLog();
        byte[] rx = cmd.Encode([1, 3, 4, 0, 0, 0x41, 0xcc]);
        await using var session = await SerialSession.ConnectAsync(new("Fake"), log, () => new Port(rx));
        using var client = new SerialModbusClient(session, log);
        Assert.Equal(new byte[] { 0, 0, 0x41, 0xcc }, await client.ExecuteAsync(cmd, 3000));
        Assert.Equal(rx, client.LastRx);
        Assert.Equal(cmd.Build(), client.LastTx);
        Assert.Equal(rx.Length, log.State.Rx);
    }

    [Theory]
    [InlineData(ModbusMode.Rtu)]
    [InlineData(ModbusMode.Ascii)]
    [InlineData(ModbusMode.Tcp)]
    public void RejectsMismatchedResponseAndExceptions(ModbusMode mode)
    {
        var cmd = new PollGroup { Count = 1 }.Read(mode);
        void Parse(byte[] frame) => ModbusClient.Parse(cmd, cmd.Body(), cmd.Build(), frame);
        Assert.Throws<InvalidDataException>(() => Parse(cmd.Encode([2, 3, 2, 0, 0])));
        Assert.Throws<InvalidDataException>(() => Parse(cmd.Encode([1, 4, 2, 0, 0])));
        Assert.Throws<InvalidDataException>(() => Parse(cmd.Encode([1, 3, 1, 0])));
        Assert.Equal(2, Assert.Throws<DeviceException>(() => Parse(cmd.Encode([1, 0x83, 2]))).Code);
        var bytes = cmd.Encode([1, 3, 2, 0, 0]);
        bytes[mode == ModbusMode.Tcp ? 1 : 4] ^= 1;
        Assert.Throws<InvalidDataException>(() => Parse(bytes));
    }

    [Fact]
    public async Task SerialDeadlineCancellationAndConcurrentRead()
    {
        var log = new TrafficLog();
        await using var session = await SerialSession.ConnectAsync(new("Fake"), log, () => new Port([]));
        using var client = new SerialModbusClient(session, log);
        var cmd = new PollGroup().Read(ModbusMode.Rtu);
        using var cancel = new CancellationTokenSource();
        var pending = client.ExecuteAsync(cmd, 5000, cancel.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ExecuteAsync(cmd, 5000));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<TimeoutException>(() => client.ExecuteAsync(cmd, 80));
    }

    [Fact]
    public async Task SimulatedRegistersAndBitsAreAddressedFromZero()
    {
        using var master = new DemoModbusClient();
        var group = new PollGroup();
        var bytes = await master.ExecuteAsync(group.Read(ModbusMode.Rtu), 2000);
        Assert.Equal("41CC", group.Rows(bytes).ElementAt(1).Hex);
        var bits = new PollGroup { Function = 2, Count = 13, Address = 1 };
        var packed = await master.ExecuteAsync(bits.Read(ModbusMode.Ascii), 2000);
        Assert.Equal(new byte[] { 0x55, 0x15 }, packed);
        Assert.Equal("1.4", bits.Rows(packed).Last().Offset);
    }
}
