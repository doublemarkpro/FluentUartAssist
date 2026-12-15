using System.Net;
using System.Net.Sockets;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class NetworkTests
{
    [Fact]
    public async Task LoopbackTcpReadsSplitFramesMatchesTransactionsAndVerifiesWrite()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var master = await TcpModbusClient.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(stop.Token);
        var stream = peer.GetStream();
        var frame = new byte[12];
        var read = master.ExecuteAsync(new PollGroup { Count = 2 }.Read(ModbusMode.Tcp), 3000, stop.Token);
        await stream.ReadExactlyAsync(frame, stop.Token);
        Assert.Equal("000100000006010300000002", Convert.ToHexString(frame));
        await stream.WriteAsync(new byte[] { 0,1,0 }, stop.Token);
        await Task.Delay(5, stop.Token);
        await stream.WriteAsync(new byte[] { 0,0,7,1,3,4,0,0,0x41,0xcc }, stop.Token);
        Assert.Equal("000041CC", Convert.ToHexString(await read));
        var write = master.ExecuteAsync(new(ModbusMode.Tcp, 6, "1", "3", "15"), 3000, stop.Token);
        await stream.ReadExactlyAsync(frame, stop.Token);
        Assert.Equal("00020000000601060003000F", Convert.ToHexString(frame));
        await stream.WriteAsync(frame, stop.Token);
        Assert.Empty(await write);
        var mismatch = master.ExecuteAsync(new PollGroup().Read(ModbusMode.Tcp), 3000, stop.Token);
        await stream.WriteAsync(frame, stop.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => mismatch);
        Assert.True(master.IsBroken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutOrTruncatedStreamResetsConnection(bool close)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var master = await TcpModbusClient.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var peer = await listener.AcceptTcpClientAsync();
        await peer.GetStream().WriteAsync(new byte[] { 0,1,0,0,0,7,1 });
        var task = master.ExecuteAsync(new PollGroup().Read(ModbusMode.Tcp), close ? 2500 : 250);
        if (close)
        {
            await peer.GetStream().ReadExactlyAsync(new byte[12]);
            peer.Close();
            await Assert.ThrowsAsync<EndOfStreamException>(() => task);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => task);
        Assert.True(master.IsBroken);
        Assert.Equal(7, master.LastRx.Length);
    }

    [Theory]
    [InlineData(5, "1", 1, "01")]
    [InlineData(6, "0x7FFE", 1, "7FFE")]
    [InlineData(15, "1,0,1", 3, "05")]
    [InlineData(16, "0,123", 2, "0000007B")]
    public async Task WritesCanBeReadBack(byte fn, string input, int count, string expected)
    {
        using var demo = new DemoModbusClient();
        var write = new ModbusRequest(ModbusMode.Rtu, fn, "1", "5", input);
        await demo.ExecuteAsync(write, 2000);
        var read = write with { Function = (byte)(fn is 5 or 15 ? 1 : 3), Argument = count.ToString() };
        Assert.Equal(expected, Convert.ToHexString(await demo.ExecuteAsync(read, 2000)));
        await Assert.ThrowsAsync<ArgumentException>(() => demo.ExecuteAsync(write with { Unit = "0" }, 2000));
        Assert.Throws<InvalidDataException>(() => ModbusClient.Parse(write, write.Body(), write.Build(), write.Encode([1, fn, 0,0,0,0])));
    }
}
