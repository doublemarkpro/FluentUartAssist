using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LyLinkWirelessTests
{
    private static readonly byte[] Query = [0x80, 0x66, 5];
    private static readonly byte[] Empty = [0x80, 0, 5, 0, 0xff, 1, 0, 0];
    private static readonly byte[] Pairing = [0x80, 0, 5, 0, 0xff, 2, 0, 0];
    private static readonly byte[] Connected = [0x80, 0, 5, 1, 0, 4, 1, 0, .. Entry(0, 3, 0xab, "主板")];
    private static readonly byte[] Two = [0x80, 0, 5, 2, 0, 4, 1, 7,
        .. Entry(0, 3, 0xab, "主板"), .. Entry(4, 4, 0xff, "B")];

    // Use a nonzero reserved byte and junk after the C string terminator to check the 25-byte stride.
    private static byte[] Entry(byte index, byte flags, byte last, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        var field = new byte[16];
        field[^1] = 0x41;
        bytes.CopyTo(field, 0);
        field[bytes.Length] = 0;
        return [index, flags, 0x00, 0x01, 0x0a, 0x20, 0x90, last, .. field, 0xf0];
    }

    private sealed class Script(params (byte[] Command, byte[] Reply)[] packets)
    {
        private int _next;
        public byte[] Exchange(byte[] command)
        {
            Assert.True(_next < packets.Length, "Unexpected " + Convert.ToHexString(command));
            var packet = packets[_next++];
            Assert.Equal(packet.Command, command);
            return packet.Reply;
        }
        public void Complete() => Assert.Equal(packets.Length, _next);
    }

    [Fact]
    public void ListDecodesSparseIndexesFlagsAndUtf8AliasesWithoutQueryingAnythingElse()
    {
        var script = new Script((Query, Two), (Query, Empty), (Query, [0x80, 0, 5, 1, 0, 4, 2, 2,
            .. Entry(0, 3, 0xab, "")]));
        var client = new LyLinkClient(script.Exchange);
        var link = client.ReadWireless();
        Assert.Equal(LyLinkWirelessState.Connected, link.State);
        Assert.Equal(LyLinkWirelessRole.Host, link.Role);
        Assert.Equal(0, link.ActiveIndex);
        Assert.True(link.PeerTarget && link.PeerUsb && link.PeerRtt);
        Assert.Collection(link.Peers,
            p => Assert.Equal(new LyLinkPeer(0, "00:01:0A:20:90:AB", "主板", true, true, false), p),
            p => Assert.Equal(new LyLinkPeer(4, "00:01:0A:20:90:FF", "B", false, false, true), p));
        var blank = client.ReadWireless();
        Assert.Null(blank.ActiveIndex);
        Assert.Empty(blank.Peers);
        Assert.Equal(LyLinkWirelessRole.None, blank.Role);
        var remote = client.ReadWireless();
        Assert.Equal(LyLinkWirelessRole.Remote, remote.Role);
        Assert.False(remote.PeerTarget);
        Assert.True(remote.PeerUsb);
        Assert.False(remote.PeerRtt);
        Assert.Empty(Assert.Single(remote.Peers).Alias);
        script.Complete();
    }

    [Fact]
    public void DiagnosticsRespectTheDeviceLengthAndRejectShortText()
    {
        byte[] cmd = [0x80, 0x65];
        var script = new Script((cmd, [0x80, 0, 9, .. "rssi=-65\0junk"u8]), (cmd, [0x80, 0, 4, 65]));
        var client = new LyLinkClient(script.Exchange);
        Assert.Equal("rssi=-65", client.ReadWirelessDiagnostics());
        Assert.Throws<InvalidDataException>(() => client.ReadWirelessDiagnostics());
        script.Complete();
    }

    [Fact]
    public void UnsupportedShortOrAmbiguousListsNeverYieldPartialPeers()
    {
        var script = new Script((Query, [0x80, 0, 1]), (Query, Empty[..4]), (Query, Two[..^1]),
            (Query, [.. Two[..33], .. Entry(0, 0, 0xff, "B")]),
            (Query, [.. Two[..33], .. Entry(4, 0, 0xab, "B")]));
        var client = new LyLinkClient(script.Exchange);
        Assert.Throws<NotSupportedException>(() => client.ReadWireless());
        for (int i = 0; i < 4; i++) Assert.Throws<InvalidDataException>(() => client.ReadWireless());
        script.Complete();
    }

    [Fact]
    public void PairAndCancelAreSeparatelyConfirmedAndDoNotClearPairings()
    {
        var script = new Script((Query, Empty),
            (Query, Empty), ([0x80, 0x66, 1], [0x80, 0]), (Query, Pairing),
            (Query, Pairing), ([0x80, 0x66, 2], [0x80, 0, 2]), (Query, Empty));
        var client = new LyLinkClient(script.Exchange);
        var pairing = client.ApplyWireless(LyLinkWirelessAction.Pair, client.ReadWireless());
        Assert.Equal(LyLinkWirelessState.Pairing, pairing.State);
        Assert.Equal(LyLinkWirelessState.Unpaired, client.ApplyWireless(LyLinkWirelessAction.Cancel, pairing).State);
        script.Complete();
    }

    [Fact]
    public void SwitchingUsesTheMacAndNeverForcesOrAssumesAnImmediateRadioConnection()
    {
        byte[] pending = [0x80, 0, 5, 2, 4, 3, 1, 0, .. Entry(0, 0, 0xab, "主板"), .. Entry(4, 5, 0xff, "B")];
        var script = new Script((Query, Two), (Query, Two),
            ([0x80, 0x66, 9, 0, 1, 0x0a, 0x20, 0x90, 0xff, 0], [0x80, 0, 9, 4]), (Query, pending));
        var client = new LyLinkClient(script.Exchange);
        var before = client.ReadWireless();
        var after = client.ApplyWireless(LyLinkWirelessAction.Select, before, before.Peers[1]);
        Assert.Equal(4, after.ActiveIndex);
        Assert.True(after.Peers[1].Active);
        Assert.False(after.Peers[1].Connected);
        script.Complete();
    }

    [Fact]
    public void DisconnectDoesNotRemoveAndExplicitRemovalIsByIndex()
    {
        byte[] offline = [0x80, 0, 5, 1, 0, 3, 1, 0, .. Entry(0, 1, 0xab, "主板")];
        var script = new Script((Query, Connected),
            (Query, Connected), ([0x80, 0x66, 8, 0], [0x80, 0]), (Query, offline),
            (Query, offline), ([0x80, 0x66, 6, 0], [0x80, 0]), (Query, Empty));
        var client = new LyLinkClient(script.Exchange);
        var offlineLink = client.ApplyWireless(LyLinkWirelessAction.Disconnect, client.ReadWireless());
        var peer = Assert.Single(offlineLink.Peers);
        Assert.False(peer.Connected);
        Assert.Empty(client.ApplyWireless(LyLinkWirelessAction.Remove, offlineLink, peer).Peers);
        script.Complete();
    }

    [Fact]
    public void RenameChecksTheUtf8ByteLimitAndWritesOnlyAnIntactAlias()
    {
        const string alias = "测试节点甲";
        var script = new Script((Query, Two), (Query, Two),
            ([0x80, 0x66, 7, 4, 15, .. "测试节点甲"u8], [0x80, 0]),
            (Query, [.. Two[..33], .. Entry(4, 4, 0xff, alias)]));
        var client = new LyLinkClient(script.Exchange);
        var link = client.ReadWireless();
        foreach (string invalid in new[] { "", "   ", "A\0B", "test\nline", alias + "!", "1234567890123456" })
            Assert.Throws<ArgumentException>(() => client.ApplyWireless(LyLinkWirelessAction.Rename, link, link.Peers[1], invalid));
        var after = client.ApplyWireless(LyLinkWirelessAction.Rename, link, link.Peers[1], $" {alias} ");
        Assert.Equal(alias, after.Peers[1].Alias);
        script.Complete();
    }

    [Fact]
    public void InvalidActionsAreRejectedBeforeAnyWriteOrRefresh()
    {
        var script = new Script((Query, Two), (Query, Pairing));
        var client = new LyLinkClient(script.Exchange);
        var link = client.ReadWireless();
        var pairing = client.ReadWireless();
        Assert.Throws<ArgumentException>(() => client.ApplyWireless(LyLinkWirelessAction.Remove, link));
        Assert.Throws<ArgumentException>(() => client.ApplyWireless(LyLinkWirelessAction.Select, link, link.Peers[1] with { Index = 0 }));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Remove, link, link.Peers[0]));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Cancel, link));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Pair, pairing));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Pair, link with { Peers = new LyLinkPeer[8] }));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless((LyLinkWirelessAction)255, link));
        script.Complete();
    }

    [Fact]
    public void ChangedAddressIndexOrActivityPreventsTheWrite()
    {
        var script = new Script((Query, Two),
            (Query, [.. Two[..33], .. Entry(4, 4, 0x99, "B")]),
            (Query, [.. Two[..33], .. Entry(1, 4, 0xff, "B")]),
            (Query, [0x80, 0, 5, 2, 4, 4, 1, 7, .. Entry(0, 0, 0xab, "主板"), .. Entry(4, 7, 0xff, "B")]));
        var client = new LyLinkClient(script.Exchange);
        var link = client.ReadWireless();
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Remove, link, link.Peers[1]));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Rename, link, link.Peers[1], "C"));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Disconnect, link));
        script.Complete();
    }

    [Fact]
    public void FailedAcknowledgementAndUnchangedReadbackAreNeverRetried()
    {
        byte[] remove = [0x80, 0x66, 6, 4];
        var script = new Script((Query, Two),
            (Query, Two), (remove, [0x80, 0xfe]),
            (Query, Two), (remove, [0x80, 0]), (Query, Two),
            (Query, Two), ([0x80, 0x66, 7, 4, 1, 67], [0x80, 0]), (Query, Two));
        var client = new LyLinkClient(script.Exchange);
        var link = client.ReadWireless();
        for (int i = 0; i < 2; i++)
            Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Remove, link, link.Peers[1]));
        Assert.Throws<InvalidOperationException>(() => client.ApplyWireless(LyLinkWirelessAction.Rename, link, link.Peers[1], "C"));
        script.Complete();
    }
}
