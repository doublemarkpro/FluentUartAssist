using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicInspectionTests
{
    private readonly LogicCapture _cap = new(1_000_000, 1600,
        [new(2, "idle", true, []), new(4, "TX", true, [100, 200, 300, 400, 500, 600, 700, 800, 900, 1000])], []);

    [Fact]
    public void FreshCaptureStartsWithRawWaveformsAndOnlyExplicitDecodeReportsFailure()
    {
        var first = LogicReport.Prepare(_cap);
        Assert.True(first.Pending);
        Assert.Empty(first.Plan.Buses);
        var draft = LogicBus.Draft(LogicKind.Uart, _cap, []);
        Assert.Equal(4, draft.A);
        var prepared = LogicReport.Prepare(_cap with { Rate = 10000, Buses = [draft] });
        Assert.Null(prepared.Failure);
        Assert.Contains("尚未", prepared.EmptyReason);
        var failed = prepared.Decode();
        Assert.Contains("采样率", failed.Failure);
        Assert.Contains("解码失败", failed.EmptyReason);
        var idle = LogicReport.Prepare(_cap with { Channels = [_cap.Channels[0]] }, failed);
        Assert.Contains("无跳变", idle.EmptyReason);
        Assert.Empty(idle.Plan.Buses);
    }

    [Fact]
    public void RepeatKeepsDecoderAndFieldAndCanBeCancelled()
    {
        var report = new LogicReport(_cap, new([new(LogicKind.Uart, 4, Baud: 10000)]), [], new());
        var prepared = LogicReport.Prepare(_cap, report);
        Assert.True(prepared.Pending);
        Assert.Same(report.Plan, prepared.Plan);
        Assert.Empty(prepared.Frames);
        var next = prepared.Decode();
        Assert.Same(report.Field, next.Field);
        Assert.False(next.Pending);
        Assert.Null(next.EmptyReason);
        Assert.Equal(0x55, Assert.Single(next.Frames).Bytes.Single());
        var again = LogicReport.Prepare(_cap, next);
        Assert.Empty(again.Frames);
        Assert.True(again.Pending);
        Assert.Throws<OperationCanceledException>(() => again.Decode(new(true)));
    }

    [Fact]
    public void DeletingDecoderClearsDependentPairAndLastRemovalSurvivesRecapture()
    {
        var plan = new LogicPlan([new(LogicKind.Uart, 2), new(LogicKind.Uart, 4, Baud: 10000)], Tx: 2, Rx: 4);
        var report = new LogicReport(_cap, plan, [], new());
        var remaining = report.WithoutDecoder(0);
        Assert.Equal((-1, -1), (remaining.Plan.Tx, remaining.Plan.Rx));
        Assert.Equal(4, Assert.Single(remaining.Plan.Buses).A);
        Assert.Same(report.Field, remaining.Field);
        var decoded = remaining.Decode();
        Assert.Single(decoded.Frames);
        var empty = decoded.WithoutDecoder(0);
        Assert.Null(empty.Field);
        Assert.True(empty.Pending);
        Assert.Empty(empty.Frames);
        Assert.Empty(LogicReport.Prepare(_cap, empty).Plan.Buses);
        Assert.Empty(empty.Decode().Frames);
        Assert.Equal(2, report.Plan.Buses.Length);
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
