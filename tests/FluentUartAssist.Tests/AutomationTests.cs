using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class AutomationTests
{
    [Fact]
    public void CsvPreservesWhitespaceQuotesEncodingAndRuleOptions()
    {
        var row = new CommandSpec("一,\"二\"", "  文本\r\n末尾 ", Ending: LineEnding.CrLf, Encoding: Charset.Gbk,
            Escapes: true, Check: Checksum.Modbus, Trigger: "PING", DelayMs: 50);
        var encoded = Charset.Utf8.EncodingFor().GetBytes(CommandCsv.Write([row]));
        Assert.Equal(row, Assert.Single(CommandCsv.Read(encoded)));
    }

    [Fact]
    public void CsvSupportsChineseColumnAliasesAndGbk()
    {
        var legacy = Charset.Gbk.EncodingFor().GetBytes("指令名称,指令数据,类型,延时(ms)\r\n测试,00 ff,HEX,120");
        var item = Assert.Single(CommandCsv.Read(legacy));
        Assert.Equal("测试", item.Name);
        Assert.Equal(120, item.DelayMs);
        Assert.Equal(new byte[] { 0, 255 }, item.Build().Bytes);
        Assert.Throws<InvalidDataException>(() => CommandCsv.Read("Name,Data,Type\nA,FF,HEX\nB,GG,HEX"u8.ToArray()));
    }

    [Fact]
    public void ReplyMatchesSplitInputAndLimitsEchoes()
    {
        var matcher = new ReplyMatcher([new("test", "PONG", Trigger: "PING")]);
        Assert.Empty(matcher.Feed("foo PI"u8.ToArray(), 1000));
        Assert.Equal("PONG"u8.ToArray(), Assert.Single(matcher.Feed("NG"u8.ToArray(), 1020)));
        Assert.Empty(matcher.Feed("PING"u8.ToArray(), 1050));
        Assert.Single(matcher.Feed("PING"u8.ToArray(), 1200));
        Assert.Throws<ArgumentException>(() => new ReplyMatcher([new("1", "B", Trigger: "A"), new("2", "A", Trigger: "B")]));
    }

    [Fact]
    public async Task LiveReplyStopsCleanly()
    {
        var log = new TrafficLog();
        await using var port = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        var reply = LogConsumer.Reply(log, port, [new("test", "PONG", Trigger: "PING")]);
        await port.SendAsync("PING"u8.ToArray());
        using var timeout = new CancellationTokenSource(3000);
        while (log.State.Rx < 8) await Task.Delay(1, timeout.Token);
        await reply.DisposeAsync();
        await port.SendAsync("PING"u8.ToArray());
        await Task.Delay(140);
        Assert.Equal(12, log.State.Tx);
    }

    [Fact]
    public async Task BatchPreservesOrderAndCount()
    {
        var log = new TrafficLog();
        await using var port = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        await Transfer.BatchAsync(port, [new("a", "1"), new("b", "2")], 3, 1, (_, _) => { }, default);
        var tx = log.Read().Entries.Where(x => x.Direction == Direction.TX).SelectMany(x => x.Bytes);
        Assert.Equal("121212"u8.ToArray(), tx.ToArray());
    }

    [Fact]
    public async Task FileSendsShortTailWithNoPadding()
    {
        var log = new TrafficLog();
        await using var port = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        using var input = new MemoryStream([1,2,3,4,5,6,7]);
        await Transfer.FileAsync(port, input, 3, 0, (_, _) => { }, default);
        var tx = log.Read().Entries.Where(x => x.Direction == Direction.TX).ToList();
        Assert.Equal([3,3,1], tx.Select(x => x.Bytes.Length));
        Assert.Equal(input.ToArray(), tx.SelectMany(x => x.Bytes));
    }

    [Fact]
    public async Task CancellingDuringFileDoesNotSendNextPacket()
    {
        var log = new TrafficLog();
        await using var port = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        using var input = new MemoryStream(new byte[8192]);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Transfer.FileAsync(port, input, 256, 20, (_, _) => cts.Cancel(), cts.Token));
        Assert.Equal(256, log.State.Tx);
    }

    [Fact]
    public async Task RecordingSurvivesClearingTheLogAndFlushesOnStop()
    {
        var log = new TrafficLog(2);
        var output = new MemoryStream();
        var record = LogConsumer.Record(log, output, true);
        log.Append(Direction.TX, [9]);
        log.Append(Direction.RX, [1, 2, 3]);
        log.Clear();
        log.Append(Direction.RX, [4, 5, 6]);
        await record.DisposeAsync();
        Assert.Null(record.Failure);
        Assert.Equal(6, record.ReceivedBytes);
        Assert.Equal(new byte[] { 1,2,3,4,5,6 }, output.ToArray());
    }

    [Fact]
    public async Task RecordingFailureLeavesAcquisitionAvailable()
    {
        var log = new TrafficLog();
        var record = LogConsumer.Record(log, new MemoryStream([], writable: false), true);
        log.Append(Direction.RX, [1,2]);
        await record.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        await record.DisposeAsync();
        Assert.NotNull(record.Failure);
        log.Append(Direction.RX, [3,4]);
        Assert.Equal(4, log.State.Rx);
    }
}
