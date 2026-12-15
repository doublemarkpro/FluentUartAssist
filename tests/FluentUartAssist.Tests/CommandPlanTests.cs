using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class CommandPlanTests
{
    [Fact]
    public void WindowPlansKeepIndependentOrderingAndSelectionWithDuplicateRows()
    {
        var a = new CommandSpec("A", "ok", Trigger: "a");
        var b = a with { };
        var c = new CommandSpec("C", "c", Group: "Extra");
        CommandSpec[] items = [a, c, b];
        var batch = new CommandPlan(false);
        var replies = new CommandPlan(true);
        batch.Synchronize([], items);
        replies.Synchronize([], items);
        Assert.Empty(batch.Snapshot());
        Assert.Equal(2, replies.Visible.Count());
        batch.SetEnabled(b, true);
        batch.SetEnabled(c, true);
        batch.Group = "常用";
        batch.Move(b, -1);
        Assert.Same(b, Assert.Single(batch.Snapshot()));
        Assert.Same(a, replies.Visible.First());
        Assert.Empty(replies.Snapshot());
        batch.Group = null;
        Assert.Same(b, batch.Visible.First());
        Assert.Same(c, batch.Snapshot().Last());
        var snapshot = batch.Snapshot();
        var edited = b with { Payload = "new", Trigger = "" };
        batch.Synchronize(items, [a, c, edited]);
        replies.Synchronize(items, [a, c, edited]);
        Assert.Same(c, Assert.Single(batch.Snapshot()));
        Assert.Same(edited, batch.Visible.First());
        Assert.Same(a, Assert.Single(replies.Visible));
        Assert.Same(b, snapshot[0]);
    }

    [Fact]
    public void CsvAndLegacyJsonHaveCompatibleRepeatDefaults()
    {
        var old = CommandCsv.Read("名称,内容\na,AT"u8.ToArray());
        Assert.Equal(1, old[0].RepeatCount);
        var row = old[0] with { RepeatCount = 7, DelayMs = 20 };
        Assert.Equal(row, Assert.Single(CommandCsv.Read(System.Text.Encoding.UTF8.GetBytes(CommandCsv.Write([row])))));
        Assert.Throws<InvalidDataException>(() => CommandCsv.Read("名称,内容,重复\na,AT,0"u8.ToArray()));
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """[{"Name":"old","Payload":"test"}]""");
            Assert.Equal(1, Assert.Single(CommandSpec.Load(file)).RepeatCount);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void ChineseTemplateColumnsSupportHexRulesAndBatchOptions()
    {
        var csv = "编号,延迟,重复,数据类型,指令匹配模板,指令应答模板,备注\n1,200,3,HEX,01 02,FF 00,测试"u8.ToArray();
        var rule = Assert.Single(CommandCsv.Read(csv));
        Assert.Equal(200, rule.DelayMs);
        Assert.Equal(3, rule.RepeatCount);
        Assert.Equal("测试", rule.Name);
        Assert.Equal(new byte[] { 1, 2 }, rule.Pattern().Bytes);
        Assert.Equal(new byte[] { 255, 0 }, rule.Build().Bytes);
    }

    [Fact]
    public async Task RepeatsAndFullLoopsPreserveWireOrderAndProgress()
    {
        var log = new TrafficLog();
        await using var serial = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        CommandSpec[] items = [new("A", "A", RepeatCount: 3), new("B", "42", WireFormat.Hex, RepeatCount: 2)];
        long progress = 0;
        await Transfer.BatchAsync(serial, items, 2, 1, (sent, total) =>
        {
            Assert.Equal(10, total);
            Assert.Equal(++progress, sent);
        }, default);
        Assert.Equal(10, progress);
        Assert.Equal("AAABBAAABB"u8.ToArray(), log.Read().Entries.Where(e => e.Direction == Direction.TX).SelectMany(e => e.Bytes));
        await Assert.ThrowsAsync<ArgumentException>(() => Transfer.BatchAsync(serial, [items[0] with { RepeatCount = 0 }],
            1, 0, (_, _) => { }, default));
    }

    [Fact]
    public async Task CancelStopsDuringPerItemRepeat()
    {
        var log = new TrafficLog();
        await using var serial = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transfer.BatchAsync(serial,
            [new("A", "A", DelayMs: 1000, RepeatCount: 3)], 2, 0, (_, _) => cts.Cancel(), cts.Token));
        Assert.Equal(1, log.State.Tx);
    }

    [Fact]
    public async Task DelayAndPriorityAreAppliedAndPendingReplyIsCancelled()
    {
        var log = new TrafficLog();
        await using var serial = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        CommandSpec[] rules = [new("one", "OK", Trigger: "PING"), new("two", "NO", Trigger: "IN")];
        await using (var reply = LogConsumer.Reply(log, serial, rules, 50))
        {
            await serial.SendAsync("PING"u8.ToArray());
            using var cts = new CancellationTokenSource(5000);
            while (reply.ReplyCount == 0) await Task.Delay(5, cts.Token);
            Assert.Equal(1, reply.ReplyCount);
            var written = log.Read().Entries.Where(e => e.Direction == Direction.TX).ToArray();
            Assert.Equal("OK"u8.ToArray(), written.Last().Bytes);
            Assert.True((written.Last().Time - written.First().Time).TotalMilliseconds >= 35);
        }
        var pending = LogConsumer.Reply(log, serial, rules, 300);
        await serial.SendAsync("PING"u8.ToArray());
        using var timeout = new CancellationTokenSource(3000);
        while (pending.ReceivedBytes < 4) await Task.Delay(5, timeout.Token);
        await pending.DisposeAsync();
        await Task.Delay(340);
        Assert.Equal(10, log.State.Tx);
        Assert.Equal(0, pending.ReplyCount);
    }
}
