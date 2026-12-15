using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class SerialSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task LocalLoopbackTransfersOneMiBAndClosesWithoutReplaying()
    {
        var log = new TrafficLog();
        var config = new PortOptions(PortOptions.Local);
        var session = await SerialSession.ConnectAsync(config, log);
        var bytes = Enumerable.Range(0, 16384).Select(i => (byte)i).ToArray();
        await using (session)
        {
            for (int i = 0; i < 64; i++)
                await session.SendAsync(bytes).WaitAsync(Timeout);
            using var cts = new CancellationTokenSource(Timeout);
            while (log.State.Rx < 1048576) await Task.Delay(10, cts.Token);
            Assert.Equal(1048576, log.State.Rx);
            Assert.Equal(log.State.Tx, log.State.Rx);
            using var bin = new MemoryStream();
            await TrafficLog.ExportAsync(bin, log.Read().Entries, WireFormat.Hex, true);
            Assert.True(Enumerable.Repeat(bytes, 64).SelectMany(b => b).SequenceEqual(bin.ToArray()));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync([1]));
        await using var next = await SerialSession.ConnectAsync(config, log);
        await next.SendAsync([42]).WaitAsync(Timeout);
        Assert.Equal(1048577, log.State.Tx);
    }

    [Fact]
    public async Task OpeningBusyDeviceFailsAndReleasesIt()
    {
        var dev = new TestDevice { Busy = true };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            SerialSession.ConnectAsync(new("TEST"), new(), () => dev).WaitAsync(Timeout));
        Assert.True(dev.Disposed);
    }

    [Fact]
    public async Task FailedWriteDoesNotIncrementTx()
    {
        var log = new TrafficLog();
        var dev = new TestDevice { WriteError = true };
        await using var session = await SerialSession.ConnectAsync(new("TEST"), log, () => dev);
        await Assert.ThrowsAsync<TimeoutException>(() => session.SendAsync([1]));
        await session.Completion.WaitAsync(Timeout);
        Assert.IsType<TimeoutException>(session.Failure);
        Assert.Equal(0, log.State.Tx);
        Assert.True(dev.Disposed);
    }

    [Fact]
    public async Task RemovedDeviceEndsWorkerAndRetainsLog()
    {
        var dev = new TestDevice();
        var log = new TrafficLog();
        await using var session = await SerialSession.ConnectAsync(new("TEST"), log, () => dev);
        await session.SendAsync([1, 2]).WaitAsync(Timeout);
        dev.Unplugged = true;
        await session.Completion.WaitAsync(Timeout);
        Assert.IsType<IOException>(session.Failure);
        Assert.Equal(2, log.State.Tx);
        Assert.True(dev.Disposed);
    }

    private sealed class TestDevice : ISerialDevice
    {
        public bool Busy, WriteError, Disposed;
        public volatile bool Unplugged;
        public void Open() { if (Busy) throw new UnauthorizedAccessException(); }
        public int ReadAvailable(byte[] bytes) => Unplugged ? throw new IOException() : 0;
        public void Write(byte[] bytes) { if (WriteError) throw new TimeoutException(); }
        public void Dispose() => Disposed = true;
    }
}
