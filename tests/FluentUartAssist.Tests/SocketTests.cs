using System.Net;
using System.Net.Sockets;
using FluentUartAssist.Core;
using MQTTnet.Server;
using Xunit;

namespace FluentUartAssist.Tests;

public class SocketTests
{
    private const string Host = "127.0.0.1";
    private static async Task Until(Func<bool> done, CancellationToken ct)
    {
        while (!done()) await Task.Delay(10, ct);
    }

    [Fact]
    public async Task TcpClientServerDirectedAndBroadcast()
    {
        using var cancel = new CancellationTokenSource(10000);
        var ct = cancel.Token;
        var server = new NetworkSession(new(NetworkMode.Server, "", 0), ct);
        await server.Ready;
        var a = new NetworkSession(new(NetworkMode.Client, Host, server.Local!.Port), ct);
        var b = new NetworkSession(new(NetworkMode.Client, Host, server.Local.Port), ct);
        try
        {
            await Task.WhenAll(a.Ready, b.Ready);
            await Until(() => server.Peers.Length == 2, ct);
            await a.SendAsync([0xAA, 0x55]);
            await Until(() => server.Received == 2, ct);
            var sender = server.Drain().First(e => e.Direction == Direction.RX).Endpoint;
            await server.SendAsync([1, 2, 3], sender);
            await server.SendAsync([4]);
            await Until(() => a.Received >= 4 && b.Received >= 1, ct);
            Assert.Equal(5, server.Sent);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, a.Drain().Where(e => e.Direction == Direction.RX).SelectMany(e => e.Bytes));
            Assert.Equal(1, b.Received);
            await Assert.ThrowsAsync<IOException>(() => server.SendAsync([0], "missing"));
        }
        finally { cancel.Cancel(); await Task.WhenAll(server.Completion, a.Completion, b.Completion).WaitAsync(TimeSpan.FromSeconds(3)); }
        Assert.Empty(server.Peers);
    }

    [Fact]
    public void SplitTextDoesNotMixClientsOrDatagrams()
    {
        NetworkEvent[] history =
        [
            new(default, "A", Direction.RX, [0xe4], ""),
            new(default, "B", Direction.RX, [0xe6, 0x96], ""),
            new(default, "A", Direction.RX, [0xb8, 0xad], ""),
            new(default, "B", Direction.RX, [0x87], "")
        ];
        string text = NetworkPreview.Render(history, true, WireFormat.Text, Charset.Utf8);
        Assert.Contains("中", text);
        Assert.Contains("文", text);
        Assert.DoesNotContain("中", NetworkPreview.Render(history, false, WireFormat.Text, Charset.Utf8));
    }

    [Fact]
    public async Task UdpBothDirections()
    {
        using var remote = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cancel = new CancellationTokenSource(5000);
        var ct = cancel.Token;
        var udp = new NetworkSession(new(NetworkMode.Udp, Host, ((IPEndPoint)remote.Client.LocalEndPoint!).Port), ct);
        try
        {
            await udp.Ready;
            await udp.SendAsync([0, 1, 2]);
            var msg = await remote.ReceiveAsync(ct);
            Assert.Equal(new byte[] { 0, 1, 2 }, msg.Buffer);
            await remote.SendAsync(new byte[] { 4, 5 }, msg.RemoteEndPoint, ct);
            await Until(() => udp.Received == 2, ct);
            Assert.Equal(3, udp.Sent);
        }
        finally { cancel.Cancel(); await udp.Completion; }
    }

    [Fact]
    public void SubscriptionLinesKeepOrderAndPunctuation()
    {
        var topics = MqttSubscriptions.Parse(" station/+ \r\n\rstation/+\rStation/+\n中文/1,2;3\r/+/+/status\rstation/#");
        Assert.Equal(new[] { "station/+", "Station/+", "中文/1,2;3", "/+/+/status", "station/#" }, topics);
        Assert.Empty(MqttSubscriptions.Parse("\r \r\n  "));
        Assert.Equal("#", Assert.Single(MqttSubscriptions.Parse("#")));
        Assert.Throws<ArgumentException>(() => MqttSubscriptions.Parse(new string('中', 22000)));
    }

    [Theory]
    [InlineData("dev/#/temp")]
    [InlineData("dev/te+")]
    [InlineData("+abc")]
    [InlineData("a#")]
    [InlineData("a/\0")]
    public void InvalidSubscriptionsReportOriginalLine(string filter)
    {
        var error = Assert.Throws<ArgumentException>(() => MqttSubscriptions.Parse("one\r\n\n" + filter));
        Assert.Contains("第 3 行", error.Message);
    }

    [Theory]
    [InlineData("station/+")]
    [InlineData("station/+\r\nsensor/#\nstation/+\rhome/status")]
    public async Task MqttSubscribePublishBinaryOnLoopback(string subscriptions)
    {
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        var factory = new MqttServerFactory();
        using var broker = factory.CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
            .WithDefaultEndpointPort(port).Build());
        await broker.StartAsync();
        using var cancel = new CancellationTokenSource(10000);
        var mqtt = new NetworkSession(new(NetworkMode.Mqtt, Host, port, Subscription: subscriptions), cancel.Token);
        try
        {
            await mqtt.Ready;
            await Assert.ThrowsAsync<ArgumentException>(() => mqtt.SendAsync([1], "station/#"));
            await mqtt.SendAsync([1, 0, 255], "station/A");
            await Until(() => mqtt.Received == 3, cancel.Token);
            var rx = Assert.Single(mqtt.Drain(), e => e.Direction == Direction.RX);
            Assert.Equal("station/A", rx.Endpoint);
            Assert.Equal(new byte[] { 1, 0, 255 }, rx.Bytes);
            var message = new MqttMessage(rx, WireFormat.Hex, Charset.Utf8);
            Assert.True(message.Matches(Direction.RX, "station/A"));
            Assert.Equal("01 00 FF", message.Body);
            Assert.Equal("3 B", message.Size);
            if (subscriptions.Contains('\n'))
            {
                await mqtt.SendAsync([0], "other/status");
                await mqtt.SendAsync([2], "sensor/A/voltage");
                await mqtt.SendAsync([3], "home/status");
                await Until(() => mqtt.Received >= 5, cancel.Token);
                var received = mqtt.Drain().Where(e => e.Direction == Direction.RX).ToArray();
                Assert.Equal(new[] { "sensor/A/voltage", "home/status" }, received.Select(e => e.Endpoint));
                Assert.Equal(5, mqtt.Received);
            }
        }
        finally
        {
            cancel.Cancel();
            await mqtt.Completion;
            await broker.StopAsync(new MqttServerStopOptionsBuilder().Build());
        }
    }

    [Fact]
    public async Task PortConflictFailsBeforeReady()
    {
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var server = new NetworkSession(new(NetworkMode.Server, "", 0, LocalPort: ((IPEndPoint)reserve.LocalEndpoint).Port), CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => server.Ready);
        await server.Completion;
    }
}
