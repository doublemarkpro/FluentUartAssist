using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicSamplingTests
{
    private static LogicSampling Settings => new(1_000_000, 1024, [new(2, LogicCondition.Rising), new(7, LogicCondition.High)]);

    private static byte[] Pack(int count, Func<int, bool> a, Func<int, bool> b)
    {
        var data = new byte[count / 4];
        for (int i = 0; i < count; i++)
        {
            int pos = i / 64 * 16 + i % 64 / 8;
            if (a(i)) data[pos] |= (byte)(1 << (i % 8));
            if (b(i)) data[pos + 8] |= (byte)(1 << (i % 8));
        }
        return data;
    }

    [Fact]
    public void OnlyMatchExactDevices()
    {
        Assert.Null(DsLogic.FromPath("usb#vid_0483&pid_0020#123"));
        var dev = DsLogic.FromPath(@"\\?\usb#vid_2a0e&pid_0020#123");
        Assert.Equal("DSLogic Plus", dev!.Model);
        Assert.Null(DsLogic.FromPath("usb#vid_2a0e&pid_002c#456")!.Image);
    }

    [Fact]
    public void SetupUsesRealChannelNumbers()
    {
        var block = DsLogic.StreamSetup(Settings);
        Assert.Equal(372, block.Length);
        Assert.Equal(0xF5A5F5A5, BitConverter.ToUInt32(block));
        Assert.Equal(0x0A02, BitConverter.ToUInt16(block, 36));
        Assert.Equal(0x84, BitConverter.ToUInt16(block, 38));
        Assert.Equal(100, BitConverter.ToUInt16(block, 10));
        Assert.Equal(0xFA5AFA5A, BitConverter.ToUInt32(block, 368));
        Assert.Throws<ArgumentException>(() => DsLogic.StreamSetup(Settings with { Rate = 100_000_000, Pins = [new(0), new(1), new(2), new(3)] }));
    }

    [Theory]
    [InlineData(1536, 25)]
    [InlineData(2523, 51)]
    [InlineData(3219, 99)]
    [InlineData(3501, 0)]
    public void EdgesAcrossPacketsAndWrappedHistory(int edge, int position)
    {
        var s = new LogicSampler(Settings with { Position = position });
        byte[] raw = Pack(5000 / 64 * 64, i => i == 400 || i >= edge, i => i > 1000);
        var frames = new List<LogicWindow>();
        foreach (var chunk in raw.Chunk(13)) s.Feed(chunk, frames.Add);
        var win = Assert.Single(frames);
        int pre = 1024 * position / 100;
        Assert.Equal(edge - pre, win.First);
        Assert.Equal(pre, win.Trigger);
        var ch = win.Wave().Channel(2);
        Assert.True(ch.High(pre));
        if (pre > 0) Assert.False(ch.High(pre - 1));
        Assert.True(s.Done);
    }

    [Fact]
    public void RepeatsCanTriggerOnFallingOrRisingAndNeverRecountEdges()
    {
        var s = new LogicSampler(Settings with { Repeat = 2, Any = true, Pins = [new(0, LogicCondition.Falling), new(1, LogicCondition.Rising)] });
        var frames = new List<LogicWindow>();
        s.Feed(Pack(4096, i => i < 512, i => i >= 2401), frames.Add);
        Assert.Equal(new long[] { 256, 2145 }, frames.Select(f => f.First));
        Assert.True(s.Done);
    }

    [Fact]
    public void ForceWhileWaitingAndRejectMalformedSettings()
    {
        var s = new LogicSampler(Settings);
        var frames = new List<LogicWindow>();
        s.Feed(new byte[1024], frames.Add);
        Assert.True(s.Waiting);
        s.TriggerNow();
        s.Feed(new byte[1024], frames.Add);
        Assert.Equal(4096 - 256, Assert.Single(frames).First);
        Assert.Throws<ArgumentException>(() => new LogicSampler(Settings with { Pins = [new(1), new(1)] }));
        Assert.Throws<ArgumentException>(() => new LogicSampler(Settings with { Depth = 5 }));
    }

    [Fact]
    public async Task ContinuousStopFlushesPartialFileAndCanBeReopened()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var config = Settings with { Pins = [new(2), new(7)], Repeat = 0 };
            var session = new LogicSession(config, dir);
            using var stop = new CancellationTokenSource();
            await session.RunAsync((sampler, send, tick, token) =>
            {
                sampler.Feed(Pack(2560, i => i % 23 == 0, i => i > 2200), send);
                tick(sampler);
                stop.Cancel(); token.ThrowIfCancellationRequested();
            }, _ => { }, stop.Token);
            Assert.Equal(3, session.Saved);
            var capture = LogicCapture.Open(session.LastFile!);
            Assert.Equal(512, capture.Count);
            Assert.True(capture.Channel(7).High(153));
            Assert.False(capture.Channel(7).High(152));
            Assert.Empty(Directory.GetFiles(dir, "*.part"));
            Assert.Contains("手动停止", File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*.txt"))));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task TriggerMarkerSurvivesDiskRoundTrip()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var session = new LogicSession(Settings, dir);
            await session.RunAsync((s, p, t, c) => s.Feed(Pack(2048, i => i >= 633, _ => true), p), _ => { }, default);
            var cap = LogicCapture.Open(session.LastFile!);
            Assert.Equal(256L, cap.TriggerSample);
            Assert.Equal(cap.TriggerSample, Assert.Single(cap.Channel(2).Edges));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task InterruptedSourceIsNotReportedAsSuccessful()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var session = new LogicSession(Settings, dir);
            await Assert.ThrowsAsync<IOException>(() => session.RunAsync((s, p, t, c) => s.Feed([0, 1], p), _ => { }, default));
            Assert.Contains("未完成", File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*.txt"))));
        }
        finally { Directory.Delete(dir, true); }
    }
}
