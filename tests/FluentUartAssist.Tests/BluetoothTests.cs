using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class BluetoothTests
{
    [Theory]
    [InlineData("", "", true, false)]
    [InlineData("   ", "", true, false)]
    [InlineData("", "  ", false, true)]
    [InlineData(null, "未命名", false, false)]
    [InlineData("DCW3-10-01-25080010", "  dcw3-10 ", true, true)]
    [InlineData("设备-01", "备-0", false, true)]
    [InlineData("HIS-c8ff", "dcw", false, false)]
    public void ScanMatchesOnlyAdvertisedNames(string? name, string query, bool hideUnnamed, bool expected)
        => Assert.Equal(expected, new BleNameFilter(query, hideUnnamed).Matches(name));

    [Fact]
    public void ScanShowsDeviceWhenNameArrivesLater()
    {
        var filter = new BleNameFilter("");
        Assert.False(filter.Matches(""));
        Assert.True(filter.Matches("FB-Sensor"));
    }

    private static readonly Guid Service = new("0000fff0-0000-1000-8000-00805f9b34fb");
    private static readonly BleChannel Write = new(Service, new("0000fff1-0000-1000-8000-00805f9b34fb"), 2, BleAccess.Write);
    private static readonly BleChannel Notify = new(Service, new("0000fff2-0000-1000-8000-00805f9b34fb"), 5, BleAccess.Notify);
    private static readonly BleChannel Indicate = new(Service, Guid.NewGuid(), 8, BleAccess.Indicate);

    [Fact]
    public void DiscoverUniquePairAndRespectManualChoices()
    {
        var battery = new BleChannel(Guid.NewGuid(), Guid.NewGuid(), 14, BleAccess.Notify | BleAccess.Read);
        var profile = new BleProfile().Resolve([battery, Write, Notify, Indicate]);
        Assert.Equal(Write.Key, profile.Target);
        Assert.Equal(new BleSubscription(Notify.Key, false), Assert.Single(profile.Subscriptions!));
        Assert.Equal("FFF1", BleChannel.Label(Write.Key));
        var saved = profile with { Subscriptions = [new(Indicate.Key, true), new(Notify.Key, false)] };
        Assert.Equal(saved.Subscriptions, saved.Resolve([battery, Write, Notify, Indicate]).Subscriptions);
        Assert.Empty((profile with { Subscriptions = [] }).Resolve([Write, Notify]).Subscriptions!);
        Assert.Empty(saved.Resolve([Write, Indicate with { Access = BleAccess.Notify }]).Subscriptions!);
        Assert.Null(new BleProfile().Resolve([Write, Write with { Handle = 9 }, Notify]).Target);
        Assert.Null(profile.Resolve([Write with { Service = Guid.NewGuid() }]).Target);
    }

    [Fact]
    public void SameUuidHandlesAreDistinctAndMovedTargetsRequireUniqueMatch()
    {
        var a = Write with { Handle = 6 };
        var b = Write with { Handle = 7 };
        Assert.Equal(a, BleChannel.Match([b, a], a.Key));
        Assert.Equal(a, BleChannel.Match([a], Write.Key));
        Assert.Null(BleChannel.Match([a, b], Write.Key));
        Assert.False(Write.WithoutResponse(true));
        var only = a with { Access = BleAccess.WriteNoResponse };
        Assert.True(new BleProfile().Resolve([only]).NoResponse);
        Assert.True((a with { Access = BleAccess.WriteNoResponse | BleAccess.Write }).WithoutResponse(true));
    }

    [Fact]
    public void SettingsPersistWithoutDraftOrTimerStateAndCorruptionFallsBack()
    {
        string file = Path.GetTempFileName();
        try
        {
            var source = new BleProfile { GapMs = 25, HexSend = true, Send = Charset.Gb2312, Receive = Charset.Ascii }
                .Resolve([Write, Notify]);
            LocalFiles.Save(file, source);
            var result = BleProfile.Load(file);
            Assert.Equal(source.Subscriptions, result.Subscriptions);
            Assert.Equal(source, result with { Subscriptions = source.Subscriptions });
            LocalFiles.Save(file, source with { RepeatMs = 0 });
            Assert.Equal(new BleProfile(), BleProfile.Load(file));
            File.WriteAllText(file, "{");
            Assert.Equal(new BleProfile(), BleProfile.Load(file));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(23, 20)]
    [InlineData(247, 244)]
    [InlineData(517, 512)]
    public void PayloadLimitIncludesAttOverhead(int mtu, int expected) => Assert.Equal(expected, BleWriter.PayloadLimit(mtu));

    [Fact]
    public async Task MtuChangesAndPartialWriteFailuresPreservePacketBoundaries()
    {
        var parts = new List<byte[]>();
        var writer = new BleWriter(() => parts.Count == 0 ? 23 : 35, 0, (data, _) =>
        {
            parts.Add(data);
            return Task.CompletedTask;
        });
        byte[] payload = Enumerable.Range(0, 55).Select(i => (byte)i).ToArray();
        await writer.SendAsync(payload);
        Assert.Equal([20, 32, 3], parts.Select(p => p.Length));
        Assert.Equal(payload, parts.SelectMany(p => p));
        int calls = 0;
        await Assert.ThrowsAsync<IOException>(() => new BleWriter(() => 23, 0, (_, _) =>
            ++calls == 2 ? throw new IOException() : Task.CompletedTask).SendAsync(payload));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DisconnectCancelsRepeatAndPendingChunks()
    {
        using var stop = new CancellationTokenSource();
        int calls = 0;
        var writer = new BleWriter(() => 23, 12, (_, _) =>
        {
            calls++;
            stop.Cancel();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transmissions.RepeatAsync(writer, new byte[45], 100, stop.Token));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(Charset.Utf8)]
    [InlineData(Charset.Gb2312)]
    [InlineData(Charset.Gbk)]
    public void InterleavedChannelsAndDirectionsKeepSeparateDecoderState(Charset charset)
    {
        var log = new TrafficLog(12);
        byte[] bytes = charset.EncodingFor(true).GetBytes("中文");
        log.Append(Direction.RX, bytes.AsSpan(0, 1), Notify.Key);
        log.Append(Direction.TX, bytes, Notify.Key, charset);
        log.Append(Direction.RX, [65], Indicate.Key);
        log.Append(Direction.RX, bytes.AsSpan(1), Notify.Key);
        var rows = log.Read().Entries;
        var text = new BleLogFormatter(WireFormat.Text, charset);
        Assert.Equal(["", "中文", "A", "中文"], rows.Select(text.Format));
        var hex = new BleLogFormatter(WireFormat.Hex, charset);
        Assert.Equal(Packet.FormatHex(bytes), hex.Format(rows[1]));
        Assert.Equal(bytes.Length + 1, log.State.Rx);
        Assert.Equal(bytes.Length, log.State.Tx);
    }

    [Fact]
    public async Task ExportIncludesAddressableChannelAndRawBytes()
    {
        var log = new TrafficLog(2);
        log.Append(Direction.RX, [0xE4], Notify.Key);
        log.BeginSession();
        log.Append(Direction.RX, [0xB8, 0xAD, 13, 10], Notify.Key);
        using var output = new MemoryStream();
        await BleLogFormatter.ExportAsync(output, log.Read().Entries, Charset.Utf8);
        string result = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains(Notify.Key, result);
        Assert.Contains("B8 AD 0D 0A", result);
        Assert.DoesNotContain("中", result);
        Assert.Contains(@"\r\n", result);
    }

    [Fact]
    public void EncodingsAndSharedLibraryRoundTrip()
    {
        Assert.NotNull(Packet.Create("中", WireFormat.Text, LineEnding.None, Charset.Ascii).Error);
        Assert.NotNull(Packet.Create("喆", WireFormat.Text, LineEnding.None, Charset.Gb2312).Error);
        Assert.Null(Packet.Create("喆", WireFormat.Text, LineEnding.None, Charset.Gbk).Error);
        var command = new CommandSpec("中文", "中文", Ending: LineEnding.CrLf, Encoding: Charset.Gb2312);
        Assert.Equal("D6 D0 CE C4 0D 0A", Packet.FormatHex(command.Build().Bytes));
        Assert.Equal(command, Assert.Single(CommandCsv.Read(Encoding.UTF8.GetBytes(CommandCsv.Write([command])))));
    }

    [Fact]
    public void NewNavigationEntryFollowsNetworkAndKeepsExistingOrder()
    {
        var saved = new Preferences { PageOrder = "Logic,NavNetwork,Terminal,Settings,About" };
        Assert.Equal(["Logic", "NavNetwork", "NavBluetooth", "Terminal", "Settings", "About"],
            saved.OrderedPages(["Terminal", "NavNetwork", "NavBluetooth", "Logic", "Settings", "About"]));
    }
}
