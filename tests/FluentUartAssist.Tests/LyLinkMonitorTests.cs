using System.Buffers.Binary;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkMonitorTests
{
    [Fact]
    public void StartOfSubscriptionIsDistinguishedFromSubsequentBytes()
    {
        var monitor = new LyLinkMonitor();
        LyLinkTapFrame Block(int n) => new(new byte[n], 115200, false, false, false, false, 1, 0);
        monitor.Accept(Block(530));
        monitor.Accept(Block(10));
        monitor.Accept(Block(100));
        Assert.Equal(540, monitor.InitialBytes);
        Assert.Equal(640, monitor.Counters.Rx);
        Assert.Contains("后续接收", monitor.Snapshot().Format(WireFormat.Hex, Charset.Utf8));
        monitor.Clear();
        monitor.Accept(Block(21));
        Assert.Equal(0, monitor.InitialBytes);
        Assert.Equal(21, monitor.Counters.Rx);
    }

    private static readonly byte[] Wireless = [0x80, 0x66, 5];
    private static readonly byte[] TapZero = [0x80, 0x15, 0xd0, 0, 0, 0, 0];
    private static readonly byte[] Local = [0x80, 0, 5, 0, 0xff, 1, 0, 0];
    private static readonly LyLinkRoute Host = new(LyLinkWirelessState.Connected, LyLinkWirelessRole.Host, "01:23:45:67:89:AB");
    private static readonly LyLinkTapFrame Uart = new([], 115200, false, false, false, false, 0, 0);

    private static byte[] Link(byte address = 0xab, byte role = 1, byte active = 3, byte flags = 3) =>
        [0x80, 0, 5, 1, active, 4, role, 0, 3, flags, 1, 0x23, 0x45, 0x67, 0x89, address,
            .. "board"u8, .. new byte[12]];

    private static byte[] Tap(byte[] data, byte flags = 0, uint baud = 115200, uint cursor = 1)
    {
        byte[] reply = [0x80, 0, (byte)data.Length, (byte)(data.Length >> 8), 0, 0, 0, 0, flags,
            .. data, .. "T2"u8, .. new byte[8]];
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), baud);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(reply.Length - 8), cursor);
        return reply;
    }

    private sealed class Script(params (byte[] Request, byte[] Reply)[] steps)
    {
        private int _next;
        public byte[] Exchange(byte[] request)
        {
            Assert.True(_next < steps.Length, "Unexpected request " + Convert.ToHexString(request));
            var step = steps[_next++];
            Assert.Equal(step.Request, request);
            return step.Reply;
        }
        public void Complete() => Assert.Equal(steps.Length, _next);
    }

    [Fact]
    public void RouteUsesTheConnectedMacAndRoleRatherThanTheAliasOrSlot()
    {
        Assert.Null(LyLinkRoute.From(null));
        var status = new LyLinkClient(_ => Link()).ReadWireless();
        var peer = Assert.Single(status.Peers);
        Assert.Equal(Host, LyLinkRoute.From(status));
        Assert.Equal(Host, LyLinkRoute.From(status with { ActiveIndex = 1, Peers = [peer with { Index = 1, Alias = "新名称" }] }));
        Assert.NotEqual(Host, LyLinkRoute.From(status with { Role = LyLinkWirelessRole.Remote }));
        Assert.False(LyLinkRoute.From(status with { ActiveIndex = null })!.CanSend);
        Assert.False(LyLinkRoute.From(status with { Peers = [peer with { Connected = false }] })!.CanSend);
        Assert.True(LyLinkRoute.From(new LyLinkClient(_ => Local).ReadWireless())!.CanSend);
    }

    [Theory]
    [InlineData(LyLinkWirelessState.Disabled)]
    [InlineData(LyLinkWirelessState.Unpaired)]
    public void LocalRouteRequiresAnUnambiguousLocalDestination(LyLinkWirelessState state)
    {
        var local = new LyLinkRoute(state, LyLinkWirelessRole.None, null);
        Assert.True(local.CanSend);
        Assert.True((local with { Role = LyLinkWirelessRole.Host }).CanSend);
        Assert.False((local with { Role = LyLinkWirelessRole.Remote }).CanSend);
        Assert.False((local with { Mac = Host.Mac }).CanSend);
        Assert.False((Host with { State = state }).CanSend);
    }

    [Fact]
    public void InvalidPayloadOrUnavailableRouteNeverTouchesTheTransport()
    {
        var client = new LyLinkClient(_ => throw new Exception("Unexpected HID request"));
        foreach (int size in new[] { 0, 257 })
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                LyLinkMonitor.SendChecked(client, Host, Uart, 0, new byte[size], out _));
        LyLinkRoute[] blocked = [
            Host with { Mac = null }, Host with { Role = LyLinkWirelessRole.Remote },
            Host with { Role = LyLinkWirelessRole.None }, Host with { State = LyLinkWirelessState.Unpaired },
            Host with { State = LyLinkWirelessState.Pairing }, Host with { State = LyLinkWirelessState.PairedIdle },
            Host with { State = (LyLinkWirelessState)0xff }
        ];
        foreach (var route in blocked)
            Assert.Throws<InvalidOperationException>(() => LyLinkMonitor.SendChecked(client, route, Uart, 0, [1], out _));
    }

    [Fact]
    public void WirelessChangesStopBeforeConsumingTapDataOrSendingAnything()
    {
        foreach (var reply in new[] { Link(0xac), Link(role: 2), Link(role: 0), Link(active: 1), Link(flags: 1), Local })
        {
            var script = new Script((Wireless, reply));
            LyLinkTapFrame? pending = Uart;
            Assert.Throws<InvalidOperationException>(() =>
                LyLinkMonitor.SendChecked(new(script.Exchange), Host, Uart, 0, [1], out pending));
            Assert.Null(pending);
            script.Complete();
        }
    }

    [Theory]
    [InlineData(false, 1, 115200)]
    [InlineData(true, 0, 115200)]
    [InlineData(false, 0, 9600)]
    [InlineData(false, 4, 115200)]
    [InlineData(false, 8, 115200)]
    public void ChannelChangeOrLineFaultReturnsPendingBytesButBlocksTx(bool rtt, byte flags, uint baud)
    {
        var script = new Script((Wireless, Link()), (TapZero, Tap([0xfe, 0xff], flags, baud, cursor: 2)));
        LyLinkTapFrame? pending = null;
        Assert.Throws<InvalidOperationException>(() =>
            LyLinkMonitor.SendChecked(new(script.Exchange), Host, Uart with { Rtt = rtt }, 0, [1], out pending));
        Assert.NotNull(pending);
        Assert.Equal(new byte[] { 0xfe, 0xff }, pending.Data);
        Assert.Equal(2u, pending.Cursor);
        script.Complete();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void CheckedSendWritesOnceAndLogsOnlyTheAcknowledgedPrefix(byte count, bool rtt)
    {
        byte[] data = [0x41, 0x00, 0xff];
        var script = new Script((Wireless, Link()), (TapZero, Tap([0x51], rtt ? (byte)1 : (byte)0)),
            ([0x80, 0x16, 3, 0, .. data], [0x80, 0, count, 0]));
        int sent = LyLinkMonitor.SendChecked(new(script.Exchange), Host, Uart with { Rtt = rtt }, 0, data, out var pending);
        Assert.Equal((int)count, sent);
        Assert.NotNull(pending);
        var monitor = new LyLinkMonitor();
        monitor.Accept(pending);
        monitor.Sent(sent, data, rtt);
        Assert.Equal(1L, monitor.Counters.Rx);
        Assert.Equal((long)count, monitor.Counters.Tx);
        var rows = monitor.Snapshot().Log.Entries;
        Assert.Equal(count == 0 ? 1 : 2, rows.Length);
        Assert.Equal(Direction.RX, rows[0].Direction);
        Assert.Equal(rtt ? "RTT" : "UART", rows[^1].Channel);
        if (count > 0)
        {
            Assert.Equal(Direction.TX, rows[1].Direction);
            Assert.Equal(data[..count], rows[1].Bytes);
        }
        script.Complete();
    }

    [Fact]
    public void RejectedLocalSendPreservesTheReadCursorAndNeverRetries()
    {
        var route = new LyLinkRoute(LyLinkWirelessState.Unpaired, LyLinkWirelessRole.None, null);
        var script = new Script((Wireless, Local), (TapZero, Tap([0x31])), ([0x80, 0x16, 1, 0, 0x42], [0x80, 0xfe]));
        LyLinkTapFrame? pending = null;
        Assert.Throws<InvalidOperationException>(() =>
            LyLinkMonitor.SendChecked(new(script.Exchange), route, Uart, 0, [0x42], out pending));
        Assert.NotNull(pending);
        Assert.Equal(1u, pending.Cursor);
        Assert.Equal(new byte[] { 0x31 }, pending.Data);
        script.Complete();
    }

    [Fact]
    public void Utf8SpansPacketsEvenWithInterleavedTxAndHexKeepsOriginalBytes()
    {
        var monitor = new LyLinkMonitor();
        monitor.Accept(Uart with { Data = [0xe4, 0xb8] });
        monitor.Sent(1, [0x41], false);
        monitor.Accept(Uart with { Data = [0xad, 0x0a] });
        var snapshot = monitor.Snapshot();
        string text = snapshot.Format(WireFormat.Text, Charset.Utf8);
        Assert.Contains("UART  RX  中\n", text);
        Assert.Contains("UART  TX  A", text);
        Assert.DoesNotContain("�", text);
        string hex = snapshot.Format(WireFormat.Hex, Charset.Utf8);
        Assert.Contains("E4 B8", hex);
        Assert.Contains("AD 0A", hex);
        Assert.Equal(text, snapshot.Format(WireFormat.Text, Charset.Utf8));
    }

    [Fact]
    public void EmptyLossFrameBaudAndModeChangesBreakUtf8Continuity()
    {
        foreach (var boundary in new[] { Uart with { Dropped = 3 }, Uart with { BaudRate = 9600 }, Uart with { Rtt = true } })
        {
            var monitor = new LyLinkMonitor();
            monitor.Accept(Uart with { Data = [0xe4, 0xb8] });
            monitor.Accept(boundary);
            monitor.Accept(boundary with { Dropped = 0, Data = [0xad] });
            var snapshot = monitor.Snapshot();
            Assert.Equal((long)boundary.Dropped, snapshot.Dropped);
            Assert.Equal(2, snapshot.Log.Entries.Length);
            Assert.NotEqual(snapshot.Log.Entries[0].Session, snapshot.Log.Entries[1].Session);
            string text = snapshot.Format(WireFormat.Text, Charset.Utf8);
            Assert.Contains("采集间断或通道变化", text);
            Assert.DoesNotContain("中", text);
        }
    }

    [Fact]
    public void PauseFreezesOnlyTheViewAndResumeRevealsNewBytesAndLoss()
    {
        var monitor = new LyLinkMonitor();
        monitor.Accept(Uart with { Data = [1], Dropped = uint.MaxValue });
        monitor.Pause(true);
        var frozen = monitor.Snapshot();
        monitor.Accept(Uart with { Data = [2, 3], Dropped = 2, Cursor = 22 });
        monitor.Sent(1, [4], false);
        Assert.True(monitor.Paused);
        Assert.Same(frozen, monitor.Snapshot());
        Assert.Single(frozen.Log.Entries);
        Assert.Equal((long)uint.MaxValue, frozen.Dropped);
        Assert.Equal(22u, monitor.Last!.Cursor);
        Assert.Equal(3L, monitor.Counters.Rx);
        Assert.Equal(1L, monitor.Counters.Tx);
        monitor.Pause(false);
        Assert.False(monitor.Paused);
        Assert.Equal(3, monitor.Snapshot().Log.Entries.Length);
        Assert.Equal(uint.MaxValue + 2L, monitor.Snapshot().Dropped);
    }

    [Fact]
    public void ClearResetsOnlyTheLocalViewAndCountersAndResumesFromThePreviousCursor()
    {
        var monitor = new LyLinkMonitor();
        var last = Uart with { Data = [1], Dropped = 3, Cursor = 0xf2345678 };
        monitor.Accept(last);
        monitor.Sent(1, [2], false);
        monitor.Pause(true);
        monitor.Clear();
        Assert.False(monitor.Paused);
        Assert.Empty(monitor.Snapshot().Log.Entries);
        Assert.Equal(0L, monitor.Counters.Rx);
        Assert.Equal(0L, monitor.Counters.Tx);
        Assert.Equal(0L, monitor.Dropped);
        Assert.Same(last, monitor.Last);
        var script = new Script(([0x80, 0x15, 0xd0, 0x78, 0x56, 0x34, 0xf2], Tap([3])));
        monitor.Accept(Assert.Single(LyLinkMonitor.ReadBurst(new(script.Exchange), monitor.Last!.Cursor)));
        Assert.Equal(new byte[] { 3 }, Assert.Single(monitor.Snapshot().Log.Entries).Bytes);
        script.Complete();
    }

    [Fact]
    public void ContinuousBacklogAdvancesEachCursorButYieldsToOtherProbeOperations()
    {
        uint reads = 0;
        var client = new LyLinkClient(request =>
        {
            Assert.Equal(new byte[] { 0x80, 0x15, 0xd0, (byte)reads, 0, 0, 0 }, request);
            return Tap(new byte[480], cursor: ++reads);
        });
        var frames = LyLinkMonitor.ReadBurst(client, 0);
        Assert.InRange(frames.Length, 1, 10);
        Assert.Equal((uint)frames.Length, reads);
        Assert.Equal(reads, frames[^1].Cursor);
    }

    [Fact]
    public void LocalEvictionAndDisplayTruncationAreDistinctFromProbeLoss()
    {
        var monitor = new LyLinkMonitor();
        var frame = Uart with { Data = new byte[1024] };
        for (int i = 0; i < 513; i++) monitor.Accept(frame);
        Assert.Equal(1L, monitor.Counters.Evicted);
        Assert.Equal(513L * 1024, monitor.Counters.Rx);
        Assert.Equal(0L, monitor.Dropped);
        monitor.Accept(Uart with { Data = [.. "tail"u8] });
        string recent = monitor.Snapshot().Format(WireFormat.Text, Charset.Utf8, maxBytes: 4);
        Assert.Contains("仅显示最近的记录", recent);
        Assert.Contains("tail", recent);
        Assert.DoesNotContain(@"\x00", recent);
    }
}
