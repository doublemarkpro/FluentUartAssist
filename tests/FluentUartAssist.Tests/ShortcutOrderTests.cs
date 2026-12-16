using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class ShortcutOrderTests
{
    [Theory]
    [InlineData(22)]
    [InlineData(27)]
    [InlineData(499)]
    public void NewCommandAppendsInOrderAndSurvivesReload(int count)
    {
        var old = Enumerable.Range(1, count).Select(n => new CommandSpec($"指令 {n}", $"AT+{n}", Group: n <= 22 ? "设备" : "常用")).ToList();
        var last = new CommandSpec("新增", "AT+NEW", Group: "设备");
        List<CommandSpec> next = [.. old, last];
        Assert.Equal(count, CommandLibrary.AppendStart(old, next));
        var path = Path.GetTempFileName();
        try
        {
            LocalFiles.Save(path, next);
            var restored = CommandSpec.Load(path);
            Assert.Equal(count + 1, restored.Count);
            Assert.Equal(last, restored.Last(row => row.Group == "设备"));
            Assert.Equal(old, restored.Take(count));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReplacedOrReorderedRowsMustRefreshEvenWhenIdentical()
    {
        CommandSpec a = new("AT", "AT"), b = a with { };
        Assert.Equal(0, CommandLibrary.AppendStart([a, b], [b, a, new("C", "C")]));
        Assert.Equal(0, CommandLibrary.AppendStart([a, b], [a, b with { }, new("C", "C")]));
        Assert.Equal(0, CommandLibrary.AppendStart([a, b], [a]));
    }

    [Fact]
    public void GroupReorderOnlyMovesVisibleSlotsAndNeverMutatesTheOriginal()
    {
        CommandSpec first = new("AT","AT");
        var last = first with { };
        CommandSpec hidden = new("ID","ATI", Group:"设备");
        CommandSpec other = new("Q","AT+Q");
        CommandSpec[] source = [first, hidden, other, last];
        var order = CommandLibrary.Reorder(source, "常用", 0, 2);
        Assert.Same(other, order[0]);
        Assert.Same(hidden, order[1]);
        Assert.Same(last, order[2]);
        Assert.Same(first, order[3]);
        Assert.Same(first, source[0]);
        var restored = CommandLibrary.Reorder(order, "常用", 2, 0);
        for (int i = 0; i < source.Length; i++) Assert.Same(source[i], restored[i]);
    }

    [Fact]
    public void CrossGroupOrderPersistsThroughSaveAndReload()
    {
        string path = Path.GetTempFileName();
        try
        {
            CommandSpec[] source = [new("A", "AT", Group: "G1"), new("B", "AT+ID", Group:"G2"), new("C", "AT+VER")];
            LocalFiles.Save(path, CommandLibrary.Reorder(source, null, 2, 0));
            Assert.Equal(new[] { source[2], source[0], source[1] }, CommandSpec.Load(path));
            Assert.Throws<ArgumentOutOfRangeException>(() => CommandLibrary.Reorder(source, "G1", 0, 2));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LibraryReorderLeavesTaskPrioritiesAndChecksAlone(bool replies)
    {
        var plan = new CommandPlan(replies);
        CommandSpec[] source = [new("A","A",Trigger:"X"),new("B","B",Trigger:"Y"),new("C","C",Trigger:"Z")];
        plan.Synchronize([], source);
        plan.Move(source[1], -1);
        plan.SetEnabled(source[1], true);
        plan.SetEnabled(source[2], true);
        var reordered = CommandLibrary.Reorder(source, null, 0, 2);
        plan.Synchronize(source, reordered);
        Assert.Equal(new[] { source[1], source[0], source[2] }, plan.Visible);
        Assert.Equal(new[] { source[1], source[2] }, plan.Snapshot());
        plan.Synchronize(reordered, CommandLibrary.Change(reordered, [source[2]], "其他"));
        Assert.Equal(new[] { source[1] }, plan.Snapshot());
        Assert.Equal(new[] { "B", "A", "C" }, plan.Visible.Select(i => i.Name));
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("AT\\r\\n", 1)]
    [InlineData("AT\r\nATI", 2)]
    [InlineData("AT\n\n", 3)]
    [InlineData("进度\r\n\r下一行\n", 4)]
    public void DraftCountsLogicalLinesIncludingTrailingBlanks(string value, int count) =>
        Assert.Equal(count, TerminalText.InputLines(value));
}
