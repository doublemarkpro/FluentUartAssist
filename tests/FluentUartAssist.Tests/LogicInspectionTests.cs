using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicInspectionTests
{
    private readonly LogicCapture _cap = new(1_000_000, 1600,
        [new(2, "idle", true, []), new(4, "TX", true, [100, 200, 300, 400, 500, 600, 700, 800, 900, 1000])], []);

    [Fact]
    public void FreshCaptureIsOnlyAProposalAndDoesNotHideFailures()
    {
        var first = LogicReport.Inspect(_cap, null, true);
        Assert.True(first.Pending);
        Assert.Contains("尚未", first.EmptyReason);
        Assert.Equal(4, first.Plan.Buses.Single().A);
        var failed = LogicReport.Inspect(_cap with { Rate = 10000 }, first, true);
        Assert.Contains("采样率", failed.Failure);
        Assert.Contains("解码失败", failed.EmptyReason);
        var idle = LogicReport.Inspect(_cap with { Channels = [_cap.Channels[0]] }, first, true);
        Assert.Contains("无跳变", idle.EmptyReason);
        Assert.Equal(2, idle.Plan.Buses.Single().A);
    }

    [Fact]
    public void RepeatKeepsDecoderAndFieldAndCanBeCancelled()
    {
        var report = new LogicReport(_cap, new([new(LogicKind.Uart, 4, Baud: 10000)]), [], new());
        var next = LogicReport.Inspect(_cap, report, true);
        Assert.Same(report.Field, next.Field);
        Assert.False(next.Pending);
        Assert.Null(next.EmptyReason);
        Assert.Equal(0x55, Assert.Single(next.Frames).Bytes.Single());
        Assert.Throws<OperationCanceledException>(() => LogicReport.Inspect(_cap, report, true, new(true)));
    }

    [Fact]
    public void EdgeNavigationIsStrictInBothDirections()
    {
        var channel = _cap.Channel(4);
        Assert.Null(channel.AdjacentEdge(100, false));
        Assert.Equal(200, channel.AdjacentEdge(100, true));
        Assert.Equal(100, channel.AdjacentEdge(200, false));
        Assert.Equal(1000, channel.AdjacentEdge(1100, false));
        Assert.Null(channel.AdjacentEdge(1000, true));
        Assert.Null(_cap.Channel(2).AdjacentEdge(10, false));
    }

    [Fact]
    public void OldPanelDefaultsAndNewLayoutRoundTrip()
    {
        var old = JsonSerializer.Deserialize<LogicPresentation>("""{"Channels":[],"Split":null,"Markers":{"Items":[],"Start":0,"End":0,"NextId":1}}""")!;
        old.Validate(_cap);
        Assert.Equal(320, old.DrawerWidth);
        var newer = old with { ListShare = .5, DrawerWidth = 450, Channels = [new(2, Flip: true)] };
        var copy = JsonSerializer.Deserialize<LogicPresentation>(JsonSerializer.Serialize(newer))!;
        copy.Validate(_cap);
        Assert.True(copy.Channels.Single().Flip);
        Assert.Throws<InvalidDataException>(() => (copy with { DrawerWidth = 9999 }).Validate(_cap));
    }
}
