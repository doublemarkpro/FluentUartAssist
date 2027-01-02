using FluentUartAssist.Core;
using System.Text;
using Xunit;

namespace FluentUartAssist.Tests;

public class LyLinkScopeTests
{
    private static LyLinkScope Scope(LyLinkScopeEdge edge = LyLinkScopeEdge.Continuous, int channel = 0) =>
        new(new(edge, channel, 0, 8));

    [Fact]
    public void FragmentedRowsUseInvariantNumericParsingAndKeepTheFirstCompleteSchema()
    {
        var scope = Scope();
        scope.Push("1.5e"u8, 0);
        scope.Push("-2, -4.5\r"u8, 1);
        scope.Push("\n9\t8\ninvalid\n3,4,5\n6,7\n"u8, 2);
        Assert.Equal(new[] { "CH1", "CH2" }, scope.Names);
        var rows = scope.Window(100);
        Assert.Equal(3, rows.Length);
        Assert.Equal(new double[] { .015, -4.5 }, rows[0].Values);
        Assert.Equal(1, rows[0].Received);
        Assert.False(rows[1].Gap);
        Assert.True(rows[2].Gap);
        Assert.Equal(2, scope.InvalidLines);
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.Push("1,2\n"u8, 1));
    }

    [Fact]
    public void NamedRowsRejectRepeatedChangedOrReorderedKeysAndBadValues()
    {
        var scope = Scope();
        scope.Push("A=1,A=2\n-A=1,B=2\nVin=1,Gate2=.3\nGate2=3,Vin=7\n1,2\nVin=?,Gate2=9\nVin=3,Gate2=6\n"u8, 0);
        Assert.Equal(new[] { "Vin", "Gate2" }, scope.Names);
        Assert.Equal(5, scope.InvalidLines);
        Assert.Equal(2, scope.Count);
        Assert.Equal(6, scope.Window(1)[0].Values[1]);
        Assert.True(scope.Window(1)[0].Gap);
    }

    [Fact]
    public void MalformedAndOversizedInputDoesNotConsumeTheNextRow()
    {
        var scope = Scope();
        scope.Push(Encoding.ASCII.GetBytes(new string('2', 1100)), 0);
        scope.Push("\nNaN\n-Infinity\n1e999\n1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17\n1,,2\n3,\n\0\n"u8, 0);
        Assert.Equal(8, scope.InvalidLines);
        Assert.Equal(0, scope.Count);
        scope.Push("1 2 3 4 5 6 7 8\n"u8, 0);
        Assert.Equal(8, scope.Names.Count);
        Assert.Equal(8, Assert.Single(scope.Window(1)).Values[7]);
    }

    [Theory]
    [InlineData(LyLinkScopeEdge.Rising, "-1", "2")]
    [InlineData(LyLinkScopeEdge.Falling, "1", "-2")]
    public void SingleShotNeedsAnActualCrossingAndKeepsTheConfiguredPostTriggerDepth(
        LyLinkScopeEdge edge, string start, string end)
    {
        var scope = Scope(edge, 1);
        scope.Push(Encoding.ASCII.GetBytes($"1,{end}\n2,{start}\n3,{start}\n4,{start}\n5,0\n"), 0);
        Assert.Equal(4, scope.TriggerIndex);
        Assert.False(scope.Complete);
        scope.Push("6,1\n7,2\n8,3\n9,4\n10,5\n"u8, .02);
        Assert.True(scope.Complete);
        Assert.Equal(8, scope.Total);
        Assert.Equal(8, scope.Window(1)[0].Values[0]);
        scope.Push("1,1\n"u8, 1);
        Assert.Equal(8, scope.Total);
        Assert.True(scope.Window(1)[0].Index == scope.Total - 1);
    }

    [Fact]
    public void LossAndSessionChangesDoNotBridgeTriggerEdgesOrLogFragments()
    {
        var log = new TrafficLog(2);
        var scope = Scope(LyLinkScopeEdge.Rising);
        log.Append(Direction.RX, "-1\n3"u8);
        scope.Drain(log, 1);
        log.Append(Direction.RX, "4\n"u8);
        log.Append(Direction.RX, "5\n"u8);
        log.Append(Direction.RX, "7\n"u8);
        scope.Drain(log, 2);
        Assert.Equal(1, scope.MissedBlocks);
        Assert.Equal(7, scope.Window(1)[0].Values[0]);
        Assert.True(scope.Window(1)[0].Gap);
        log.BeginSession();
        log.Append(Direction.RX, "-1\n-2\n"u8);
        scope.Drain(log, 3);
        Assert.True(scope.Window(1)[0].Gap);
        scope.Discontinuity(23);
        scope.Push("lost\n2\n"u8, 4);
        Assert.Equal(23, scope.DroppedBytes);
        Assert.Null(scope.TriggerIndex);
    }

    [Fact]
    public void RingAndFrozenWindowRemainBoundedAndCsvKeepsRealSamplePositions()
    {
        var scope = Scope();
        scope.Push(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("0\n", LyLinkScope.Capacity))), 0);
        var frozen = scope.Window(4);
        scope.Push("1\n3\n-2\n"u8, 1.01);
        Assert.Equal(LyLinkScope.Capacity, scope.Count);
        Assert.Equal(3, scope.Oldest);
        Assert.Equal(new double[] { 1, 3 }, scope.Window(2, 1).Select(r => r.Values[0]));
        Assert.All(frozen, r => Assert.Equal(0, r.Values[0]));
        var rows = scope.Window(3);
        var m = LyLinkScope.Measure(rows, 0);
        Assert.Equal(-2, m.Minimum);
        Assert.Equal(5, m.Span);
        Assert.Equal(2d / 3, m.Average);
        Assert.Equal(Math.Sqrt(14d / 3), m.Rms);
        var csv = LyLinkScope.Csv(scope.Names, rows, 32768, 1000);
        Assert.Contains("sample,received_s,gap,trigger,sample_s,CH1", csv);
        Assert.Contains("32768,1.01,0,1,32.768,1", csv);
        Assert.Throws<InvalidDataException>(() => LyLinkScope.Csv(["=unsafe"], rows, null));
    }

    [Fact]
    public async Task SharedSerialReceiverIgnoresHistoryAndTxAndLeavesTheSessionOpen()
    {
        var log = new TrafficLog();
        log.Append(Direction.RX, "old\n"u8);
        await using var owner = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        var reader = new LyLinkScope(new(LyLinkScopeEdge.Continuous, 0, 0, 128), log.State.LastId);
        await owner.SendAsync("1,2\n3,4\n"u8.ToArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (log.State.Rx < 12) await Task.Delay(5, timeout.Token);
        reader.Drain(log, 1);
        reader.Drain(log, 2);
        Assert.Equal(0, reader.InvalidLines);
        Assert.Equal(2, reader.Count);
        Assert.Equal(3, reader.Window(1)[0].Values[0]);
        Assert.False(owner.Completion.IsCompleted);
        Assert.Equal(8, log.State.Tx);
    }
}
