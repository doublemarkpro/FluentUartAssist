using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class SlaveTests
{
    private static SlaveStations Stations() => new(SlaveProfile.Example());

    [Theory]
    [InlineData(ModbusMode.Rtu)]
    [InlineData(ModbusMode.Ascii)]
    [InlineData(ModbusMode.Tcp)]
    public async Task RealMasterAndSlaveExchangeAllBasicFunctions(ModbusMode mode)
    {
        var bank = Stations();
        var log = new TrafficLog();
        var peer = new TrafficLog();
        var left = new Pipe();
        var right = new Pipe();
        left.Other = right;
        right.Other = left;
        await using var master = await SerialSession.ConnectAsync(new("TEST-A"), log, () => left);
        await using var slave = await SerialSession.ConnectAsync(new("TEST-B"), peer, () => right);
        await using var host = mode == ModbusMode.Tcp ? SlaveHost.Listen(bank, IPAddress.Loopback, 0)
            : SlaveHost.ListenSerial(bank, mode, slave, peer);
        using ModbusClient client = mode == ModbusMode.Tcp
            ? await TcpModbusClient.ConnectAsync("127.0.0.1", host.Endpoint!.Port)
            : new SerialModbusClient(master, log);
        Task<byte[]> Request(byte fn, int address, string values, int unit = 1) =>
            client.ExecuteAsync(new(mode, fn, unit.ToString(), address.ToString(), values), 1500);

        await Request(5, 0, "0");
        Assert.Equal(new byte[] { 0 }, await Request(1, 0, "1"));
        Assert.Equal(new byte[] { 1 }, await Request(1, 0, "1", 2));
        await Request(15, 2, "1 0 1 1 0 0 1 1 0 1");
        Assert.Equal(new byte[] { 0xcd, 2 }, await Request(1, 2, "10"));
        bank.Edit(1, 1, 0, [1, 1, 1]);
        Assert.Equal(new byte[] { 7 }, await Request(2, 0, "3"));
        await Request(6, 10, "0xAABB");
        await Request(16, 11, "0xCCDD 0xEEFF");
        Assert.Equal(new byte[] { 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff }, await Request(3, 10, "3"));
        Assert.Equal(new byte[6], await Request(4, 10, "3"));
        Assert.Equal(new byte[6], await Request(3, 10, "3", 2));
        var error = await Assert.ThrowsAsync<DeviceException>(() => Request(3, 255, "2"));
        Assert.Equal(2, error.Code);
        Assert.Equal(new byte[] { 0x41, 0x40 }, await Request(4, 4, "1", 3));
        await host.DisposeAsync();
        Assert.Equal(1, host.Counters.Exceptions);
        Assert.Equal(13, host.Counters.Responded);
        Assert.Null(host.Failure);
    }

    // A pair of actual SerialSession workers, without using an installed COM port.
    private sealed class Pipe : ISerialDevice
    {
        private readonly ConcurrentQueue<byte> _queue = new();
        public Pipe Other = null!;
        public void Open() { }
        public int ReadAvailable(byte[] bytes)
        {
            int i = 0;
            while (i < 4 && _queue.TryDequeue(out byte b)) bytes[i++] = b;
            return i;
        }
        public void Write(byte[] bytes) { foreach (byte b in bytes) Other._queue.Enqueue(b); }
        public void Dispose() { }
    }

    [Fact]
    public void MaskAndCombinedWriteAreAtomicAndReadAfterWriting()
    {
        var bank = Stations();
        bank.Edit(1, 2, 1, [0x1234]);
        byte[] mask = [1, 22, 0, 1, 0xff, 0, 0, 0xab];
        Assert.Equal(mask, bank.Process(mask, false).Body);
        Assert.Equal(0x12ab, bank.Read(1, 2, 1, 1)[0]);
        byte[] rw = [1, 23, 0, 1, 0, 2, 0, 1, 0, 2, 4, 0, 7, 0, 9];
        Assert.Equal(new byte[] { 1, 23, 4, 0, 7, 0, 9 }, bank.Process(rw, true).Body);
        rw[3] = 255; rw[12] = 11;
        Assert.Equal(2, bank.Process(rw, true).ExceptionCode);
        Assert.Equal(new ushort[] { 7, 9 }, bank.Read(1, 2, 1, 2));
    }

    [Fact]
    public void RejectMalformedFramesAndDoNotPartiallyModifyValues()
    {
        var bank = Stations();
        Assert.Equal(1, bank.Process([1, 0x40], false).ExceptionCode);
        Assert.Equal(3, bank.Process([1, 5, 0, 5, 0, 1], true).ExceptionCode);
        Assert.Equal(3, bank.Process([1, 3, 0, 0, 0, 126], true).ExceptionCode);
        Assert.Equal(3, bank.Process([1, 16, 0, 4, 0, 2, 4, 0, 1], true).ExceptionCode);
        Assert.Equal(2, bank.Process([1, 16, 0, 255, 0, 2, 4, 0, 1, 0, 2], true).ExceptionCode);
        Assert.Equal(0, bank.Read(1, 2, 255, 1)[0]);
        Assert.Equal(0x4140, bank.Read(1, 2, 4, 1)[0]);
        Assert.Throws<ArgumentException>(() => bank.Edit(1, 0, 1, [1, 3]));
        Assert.Equal(0, bank.Read(1, 0, 1, 1)[0]);
    }

    [Fact]
    public void BroadcastDoesNotReplyAndOnlyAffectsOnlineSerialStations()
    {
        var bank = Stations();
        bank.SetOnline(2, false);
        byte[] write = [0, 6, 0, 50, 0, 42];
        Assert.True(bank.Process(write, false).Silent);
        Assert.Equal(0, bank.Read(1, 2, 50, 1)[0]);
        Assert.True(bank.Process(write, true).Silent);
        Assert.Equal(42, bank.Read(1, 2, 50, 1)[0]);
        Assert.Equal(0, bank.Read(2, 2, 50, 1)[0]);
        Assert.Equal(42, bank.Read(3, 2, 50, 1)[0]);
        Assert.True(bank.Process([2, 3, 0, 0, 0, 1], true).Silent);
        Assert.True(bank.Process([0, 3, 0, 0, 0, 1], true).Silent);
    }

    [Theory]
    [InlineData(ModbusMode.Rtu)]
    [InlineData(ModbusMode.Ascii)]
    public void ReassembleFragmentsAndDiscardBadChecksums(ModbusMode mode)
    {
        var parser = new SlaveFramer(mode);
        var cmd = new ModbusRequest(mode, 16, "1", "10", "1 2 3");
        var good = cmd.Build();
        var bad = good.ToArray();
        bad[^3] ^= 1;
        Assert.Empty(parser.Append(good[..4]));
        var frames = parser.Append([..good[4..], ..bad, ..good]).ToArray();
        Assert.Equal(3, frames.Length);
        Assert.Equal(cmd.Body(), SlaveFramer.Decode(mode, frames[0]));
        Assert.Empty(SlaveFramer.Decode(mode, frames[1]));
        Assert.Equal(cmd.Body(), SlaveFramer.Decode(mode, frames[2]));
    }

    [Fact]
    public async Task TcpIsolatesClientsAndHandlesPipelinedReadsAndSplitHeaders()
    {
        await using var server = SlaveHost.Listen(Stations(), IPAddress.Loopback, 0);
        int port = server.Endpoint!.Port;
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, port);
        await idle.GetStream().WriteAsync(new byte[] { 1 });
        using var other = new TcpClient();
        await other.ConnectAsync(IPAddress.Loopback, port);
        var stream = other.GetStream();
        var first = new ModbusRequest(ModbusMode.Tcp, 3, "1", "1", "1", "65535");
        var second = first with { Transaction = "0", Unit = "2" };
        await stream.WriteAsync(first.Build()[..3]);
        await stream.WriteAsync(first.Build()[3..].Concat(second.Build()).ToArray());
        byte[] reply = new byte[22];
        await stream.ReadExactlyAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(first.Encode([1, 3, 2, 0x41, 0xcc]), reply[..11]);
        Assert.Equal(second.Encode([2, 3, 2, 0x41, 0xd4]), reply[11..]);
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, server.Counters.Connections);
        Assert.Null(server.Failure);
        await using var next = SlaveHost.Listen(Stations(), IPAddress.Loopback, port);
        Assert.Equal(port, next.Endpoint!.Port);
    }

    [Fact]
    public async Task ForcedExceptionOfflineRecoveryAndLimitOfHistory()
    {
        var profile = SlaveProfile.Example();
        profile.Stations[2] = profile.Stations[2] with { ExceptionCode = 6 };
        var bank = new SlaveStations(profile);
        await using var host = SlaveHost.Listen(bank, IPAddress.Loopback, 0);
        int port = host.Endpoint!.Port;
        using var c = await TcpModbusClient.ConnectAsync("127.0.0.1", port);
        var busy = new ModbusRequest(ModbusMode.Tcp, 6, "3", "10", "99");
        var error = await Assert.ThrowsAsync<DeviceException>(() => c.ExecuteAsync(busy, 1500));
        Assert.Equal(6, error.Code);
        Assert.Equal(0, bank.Read(3, 2, 10, 1)[0]);
        var read = new ModbusRequest(ModbusMode.Tcp, 3, "2", "10", "1");
        bank.SetOnline(2, false);
        await Assert.ThrowsAsync<TimeoutException>(() => c.ExecuteAsync(read, 150));
        bank.SetOnline(2, true);
        using var next = await TcpModbusClient.ConnectAsync("127.0.0.1", port);
        for (int i = 0; i < 210; i++) await next.ExecuteAsync(read, 1500);
        await host.DisposeAsync();
        Assert.Equal(212, host.Counters.Total);
        Assert.Equal(1, host.Counters.Silent);
        Assert.Equal(1, host.Counters.Exceptions);
        Assert.Equal(200, host.Recent().Length);
        host.Clear();
        Assert.Empty(host.Recent());
        Assert.Equal(0, host.Counters.Total);
    }

    [Fact]
    public async Task DelayedRepliesDoNotBlockOtherTcpClientsOrShutdown()
    {
        var profile = SlaveProfile.Example();
        profile.Stations[0] = profile.Stations[0] with { Delay = 30000 };
        var bank = new SlaveStations(profile);
        await using var host = SlaveHost.Listen(bank, IPAddress.Loopback, 0);
        int port = host.Endpoint!.Port;
        using var slow = new TcpClient();
        await slow.ConnectAsync(IPAddress.Loopback, port);
        await slow.GetStream().WriteAsync(new ModbusRequest(ModbusMode.Tcp, 6, "1", "10", "42").Build());
        for (int i = 0; i < 100 && bank.Read(1, 2, 10, 1)[0] == 0; i++) await Task.Delay(10);
        Assert.Equal(42, bank.Read(1, 2, 10, 1)[0]);
        using var fast = await TcpModbusClient.ConnectAsync("127.0.0.1", port);
        var value = await fast.ExecuteAsync(new(ModbusMode.Tcp, 3, "2", "1", "1"), 1000);
        Assert.Equal(new byte[] { 0x41, 0xd4 }, value);
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, host.Counters.Silent);
        Assert.Null(host.Failure);
    }

    [Fact]
    public async Task ServerIgnoresCorruptSerialWriteAndUnsubscribesOnStop()
    {
        var log = new TrafficLog();
        var wire = new Pipe { Other = new Pipe() };
        await using var port = await SerialSession.ConnectAsync(new("TEST-S"), log, () => wire);
        var bank = Stations();
        await using var host = SlaveHost.ListenSerial(bank, ModbusMode.Rtu, port, log);
        var write = new ModbusRequest(ModbusMode.Rtu, 6, "1", "10", "42").Build();
        var bad = write.ToArray();
        bad[^1] ^= 1;
        log.Append(Direction.RX, bad);
        for (int i = 0; i < 100 && host.Counters.Total == 0; i++) await Task.Delay(10);
        Assert.Equal(1, host.Counters.Silent);
        Assert.Equal(0, bank.Read(1, 2, 10, 1)[0]);
        await host.DisposeAsync();
        log.Append(Direction.RX, write);
        Assert.Equal(0, log.State.Tx);
        Assert.Equal(0, bank.Read(1, 2, 10, 1)[0]);
    }

    [Fact]
    public void ProfileRoundTripsAndRejectsDuplicateStationsOrInvalidCells()
    {
        var profile = SlaveProfile.Example();
        var path = Path.GetTempFileName();
        try
        {
            var areas = profile.Stations[0].Areas;
            areas[3] = areas[3].Resize(65535, 1);
            var bank = new SlaveStations(profile);
            bank.Edit(1, 3, 65535, [42]);
            bank.Snapshot().Save(path);
            var loaded = new SlaveStations(SlaveProfile.Load(path));
            Assert.Equal(42, loaded.Read(1, 3, 65535, 1)[0]);
            Assert.Equal(2, loaded.Process([1, 4, 255, 254, 0, 1], true).ExceptionCode);
            Assert.Throws<ArgumentException>(() => areas[3].Resize(65535, 2));
            profile.Stations[1] = profile.Stations[0];
            Assert.Throws<ArgumentException>(() => profile.Validate());
        }
        finally { File.Delete(path); }
    }
}
