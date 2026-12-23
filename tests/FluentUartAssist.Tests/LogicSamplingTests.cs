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

    [Theory]
    [InlineData(0, "00:00:00", "00:05:00")]
    [InlineData(8_589_824, "00:00:08", "00:04:52")]
    [InlineData(59_999_999, "00:00:59", "00:04:01")]
    [InlineData(60_000_000, "00:01:00", "00:04:00")]
    [InlineData(299_999_999, "00:04:59", "00:00:01")]
    [InlineData(300_000_000, "00:05:00", "00:00:00")]
    [InlineData(360_001_000_000, "100:00:01", "00:00:00")]
    public void LiveCountersUseWholeSecondsAndKeepTotalHours(long samples, string elapsed, string remaining)
    {
        var state = new SamplingView(samples, 0, 0, false, new(1_000_000, [0], 0, samples, 1, []));
        Assert.Equal(elapsed, state.Elapsed);
        Assert.Equal(remaining, state.Remaining(300_000_000));
        Assert.Equal("不限时", state.Remaining(0));
    }

    [Fact]
    public void LivePercentageOnlyReachesOneHundredAtTheTarget()
    {
        const long target = (long)SampleTiming.MaxDepth * RecordingPlan.MaxSegments;
        Assert.Equal(0, SamplingView.Percent(0, 0));
        Assert.Equal(50, SamplingView.Percent(LogicCapture.EdgeLimit / 2, LogicCapture.EdgeLimit));
        Assert.Equal(99.9, SamplingView.Percent(target - 1, target));
        Assert.Equal(100, SamplingView.Percent(target, target));
        Assert.Equal(100, SamplingView.Percent(target + 1, target));
    }

    [Fact]
    public void SamplingPresetsFollowTheChosenTimeOrDepthAndRespectLimits()
    {
        var timing = new SampleTiming(50000, 30000000, true);
        Assert.Contains(timing.Depth, new SampleTiming(50000, 1048576).Durations(false));
        Assert.Equal("10 min", timing.DurationLabel(timing.Depth));
        Assert.Equal("30 MSa", SampleTiming.DepthLabel(timing.Depth));
        Assert.Equal(SampleTiming.MaxDepth, timing.ChangeRate(1000000, false).Depth);
        var second = timing with { Depth = 50000 };
        Assert.Equal(2000000, second.ChangeRate(2000000, false).Depth);
        Assert.Equal(50000, (second with { KeepDuration = false }).ChangeRate(2000000, false).Depth);
        Assert.Equal(1048576, second.ChangeRate(50000, true).Depth);
        foreach (long rate in LogicSampling.Rates)
        foreach (bool continuous in new[] { false, true })
        {
            var choice = second.ChangeRate(rate, continuous);
            var sizes = choice.Durations(continuous);
            Assert.Equal(sizes.OrderDescending().Distinct(), sizes);
            Assert.All(sizes, n => Assert.InRange(n, SampleTiming.Minimum(continuous), SampleTiming.MaxDepth));
            if (choice.Depth == rate) Assert.Contains(choice.Depth, sizes);
            Assert.Equal(sizes.Length, sizes.Select(choice.DurationLabel).Distinct().Count());
        }
    }

    [Fact]
    public void DurationMenuDoesNotInsertNonstandardDepth()
    {
        var timing = new SampleTiming(1_000_000, 1_048_576);
        var labels = timing.Durations(false).Select(timing.DurationLabel).ToArray();
        Assert.Equal("30 s", labels[0]);
        Assert.Equal(["2 s", "1 s", "500 ms"], labels.SkipWhile(s => s != "2 s").Take(3));
        Assert.DoesNotContain(timing.DurationLabel(timing.Depth), labels);
        Assert.Equal("1.048576 s", timing.DurationLabel(timing.Depth));
    }

    [Theory]
    [InlineData(50000)]
    [InlineData(12500)]
    [InlineData(100001)]
    public void ExactDurationWindowsKeepEverySampleAcrossWordAndRingBoundaries(int depth)
    {
        var config = Settings with { Depth = depth, Repeat = 4, Pins = [new(0), new(1)] };
        var sampler = new LogicSampler(config);
        var frames = new List<LogicWindow>();
        static bool A(int i) => i % 17 < 4;
        static bool B(int i) => i % 43 >= 21;
        foreach (var bytes in Pack((depth * 4 + 63) / 64 * 64, A, B).Chunk(197)) sampler.Feed(bytes, frames.Add);
        Assert.True(sampler.Done);
        Assert.Equal(4, frames.Count);
        for (int n = 0; n < frames.Count; n++)
        {
            var frame = frames[n];
            Assert.Equal(n * depth, frame.First);
            Assert.Equal(depth, frame.Count);
            for (int i = 0; i < frame.Data[0].Length * 8; i++)
            {
                int index = n * depth + i;
                Assert.Equal(i < depth && A(index), (frame.Data[0][i / 8] & (1 << (i % 8))) != 0);
                Assert.Equal(i < depth && B(index), (frame.Data[1][i / 8] & (1 << (i % 8))) != 0);
            }
        }
    }

    [Fact]
    public void TenMinutesAtFiftyKHzRoundTripsWithoutDroppingTheLastPoint()
    {
        var config = new LogicSampling(50_000, 30_000_000, [new(0)]);
        var sampler = new LogicSampler(config);
        var bytes = new byte[config.Depth / 8];
        bytes[0] = 1;
        bytes[^1] = 128;
        var frames = new List<LogicWindow>();
        sampler.Feed(bytes, frames.Add);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "duration.dsl");
            Assert.Single(frames).Save(path);
            var capture = LogicCapture.Open(path);
            Assert.Equal(600000, capture.Ms(capture.Count));
            Assert.Equal(new long[] { 1, 29999999 }, capture.Channel(0).Edges);
        }
        finally { dir.Delete(true); }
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
            Assert.Equal(2560, session.StoppedCapture!.Count);
            Assert.Equal(2201, Assert.Single(LogicCapture.Open(session.StoppedFile!).Channel(7).Edges));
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

    [Theory]
    [InlineData(0, 16, 20_000_000)]
    [InlineData(1, 12, 25_000_000)]
    [InlineData(2, 6, 50_000_000)]
    [InlineData(3, 3, 100_000_000)]
    public void ProfileFiltersRatesAndKeepsPhysicalPins(int index, int maximum, long rate)
    {
        var profile = SampleProfile.Options[index];
        Assert.Equal(maximum, profile.Channels);
        Assert.Equal(rate, profile.Rates[^1]);
        var keep = profile.Select([new(15), new(7)], true);
        Assert.Equal(maximum, keep.Length);
        Assert.Contains(15, keep);
        Assert.Contains(7, keep);
        var config = Settings with { Rate = rate, Pins = keep.Select(p => new LogicPin(p)).ToArray() };
        config.Validate();
        if (index > 0)
            Assert.Throws<ArgumentException>(() => (config with { Pins = Enumerable.Range(0, maximum + 1).Select(p => new LogicPin(p)).ToArray() }).Validate());
    }

    [Fact]
    public void ReducedChannelBudgetPreservesTriggersFirst()
    {
        var selected = SampleProfile.Options[3].Select([new(1), new(2), new(5), new(15, LogicCondition.High)], false);
        Assert.Equal(new[] { 1, 2, 15 }, selected);
        Assert.Empty(SampleProfile.Options[1].Select([], false));
    }

    [Fact]
    public void ZoomedStripMatchesRawSamplesAndPreservesOneSamplePulses()
    {
        const int samples = 384 * 1024 + 192;
        static bool A(int i) => i % 8219 == 2;
        static bool B(int i) => i % 212 < 90;
        var sampler = new LogicSampler(Settings with { Repeat = 0, Pins = [new(3), new(15)] }, true);
        sampler.Feed(Pack(samples, A, B), _ => throw new Exception("Rolling preview cannot publish segments"));
        for (int scale = 6; scale <= LiveStrip.MaxScale; scale++)
        {
            var strip = sampler.Live(scale);
            Assert.Equal(1L << scale, strip.Span);
            Assert.Equal(samples, strip.End);
            Assert.InRange(strip.First, 0, samples - 1);
            Assert.True(strip.First + strip.Span >= samples);
            for (int c = 0; c < strip.Columns.Length; c++)
            {
                uint expected = 0;
                long start = strip.First + c * strip.Stride;
                if (start >= samples) { Assert.Equal(0u, strip.Columns[c]); continue; }
                for (int i = (int)start; i < Math.Min(samples, start + strip.Stride); i++)
                    expected |= (A(i) ? 1u : 65536u) | (B(i) ? 2u : 131072u);
                Assert.Equal(expected, strip.Columns[c]);
            }
        }
    }

    [Fact]
    public void WholeHistoryRetainsFirstAndLatestPulsePastFormerTwentyMHzZoomLimit()
    {
        var cfg = new LogicSampling(20_000_000, 1024, [new(0)], Repeat: 0);
        var sampler = new LogicSampler(cfg, true);
        var block = new byte[1024 * 1024];
        static void NoPublish(LogicWindow frame) => throw new InvalidOperationException();
        block[0] = 1;
        sampler.Feed(block, NoPublish);
        block[0] = 0;
        for (int i = 1; i < 256; i++) sampler.Feed(block, NoPublish);
        Assert.Equal(31, LiveStrip.Cover(sampler.Received));
        sampler.Feed([0, 0, 0, 0, 0, 0, 0, 128], NoPublish);
        Assert.Equal(32, LiveStrip.Cover(sampler.Received));
        var strip = sampler.Live(6, fullHistory: true);
        Assert.Equal((1L << 31) + 64, strip.End);
        Assert.Equal(0, strip.First);
        Assert.Equal(strip.End, strip.Span);
        Assert.Equal(2048, strip.Columns.Length);
        Assert.Equal(65537u, strip.Columns[0]);
        Assert.Equal(65537u, strip.Columns[1024]);
        Assert.Equal(65536u, strip.Columns[1023]);
        uint[] pixels = new uint[800 * 30];
        strip.Draw(pixels, 800, 1, [1]);
        Assert.Equal(1u, pixels[15 * 800]);
        Assert.Equal(1u, pixels[15 * 800 + 799]);
        Assert.Equal(0u, pixels[15 * 800 + 400]);
        Assert.Equal(1024, sampler.Tail(cfg.Depth)!.Count);
        Assert.Equal(1L << 32, sampler.Live(32).Span);
        Assert.Equal(64, sampler.Live(6).Span);
    }

    [Fact]
    public void LivePixelsShowShortPulseAndLeaveFutureAreaEmpty()
    {
        var sampler = new LogicSampler(Settings with { Repeat = 0, Pins = [new(0), new(1)] }, true);
        sampler.Feed(Pack(1024, i => i == 710, _ => true), _ => { });
        uint[] pixels = new uint[80 * 40];
        sampler.Live(11).Draw(pixels, 80, 1, [1, 2]);
        Assert.Equal(1u, pixels[10 * 80 + 27]);
        Assert.Equal(0u, pixels[10 * 80 + 26]);
        Assert.Equal(2u, pixels[24 * 80 + 39]);
        Assert.Equal(0u, pixels[24 * 80 + 40]);
    }

    [Fact]
    public async Task RollingStopPreservesWholeTraceAndKeepsLatestRawDslDespiteZoomChanges()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var cfg = Settings with { Pins = [new(2), new(15)], Repeat = 0 };
            var session = new LogicSession(cfg, dir.FullName, true);
            Assert.True(session.FullHistory);
            session.ResetZoom();
            Assert.False(session.FullHistory);
            Assert.Equal(LiveStrip.DefaultScale(cfg.Rate), session.Scale);
            session.ShowAll();
            Assert.True(session.FullHistory);
            using var cancel = new CancellationTokenSource();
            await session.RunAsync((sampler, send, tick, token) =>
            {
                sampler.Feed(Pack(8192, _ => true, _ => false), send);
                session.Scale = int.MaxValue;
                tick(sampler);
                sampler.Feed(Pack(512, _ => false, _ => true), send);
                session.Scale = -10;
                Assert.Equal(6, session.Scale);
                Assert.Equal(0, session.Saved);
                cancel.Cancel();
                token.ThrowIfCancellationRequested();
            }, _ => { }, cancel.Token);
            Assert.Equal(1, session.Saved);
            var capture = LogicCapture.Open(session.LastFile!);
            Assert.Equal(1024, capture.Count);
            Assert.Equal("CH15", capture.Channel(15).Label);
            Assert.Equal(512, Assert.Single(capture.Channel(15).Edges));
            Assert.True(capture.Channel(15).High(512));
            Assert.Equal(8704, session.StoppedCapture!.Count);
            var whole = LogicCapture.Open(session.StoppedFile!);
            Assert.Equal(8704, whole.Count);
            Assert.Equal(8192, Assert.Single(whole.Channel(15).Edges));
            Assert.True(whole.Channel(2).Initial);
            Assert.False(whole.Channel(2).High(8192));
            Assert.False(whole.Channel(15).High(8191));
            Assert.True(whole.Channel(15).High(8192));
            Assert.Empty(dir.GetFiles("*.part"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ManualStopBeforeCompletionShowsActualSamplesEvenWhileWaiting(bool armed, bool triggered)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var config = armed ? Settings : Settings with { Pins = [new(2), new(7)] };
            var session = new LogicSession(config, dir.FullName);
            using var stop = new CancellationTokenSource();
            await session.RunAsync((s, p, _, token) =>
            {
                s.Feed(Pack(640, i => i == 512, _ => triggered), p);
                stop.Cancel();
                if (!armed) token.ThrowIfCancellationRequested();
            }, _ => { }, stop.Token);
            var cap = LogicCapture.Open(session.StoppedFile!);
            Assert.Equal(session.LastFile, session.StoppedFile);
            Assert.Equal(640, cap.Count);
            Assert.Equal(new long[] { 512, 513 }, cap.Channel(2).Edges);
            Assert.Equal(triggered ? 512L : null, cap.TriggerSample);
            Assert.Equal(cap.TriggerSample, session.StoppedCapture!.TriggerSample);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RollingHistoryKeepsOneSamplePulseBeforeRingWrapAndAfter32BitBoundary()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var cfg = new LogicSampling(100_000_000, 1048576, [new(1)], Repeat: 0);
            var session = new LogicSession(cfg, dir.FullName, true);
            using var stop = new CancellationTokenSource();
            const long count = 4_350_192_256;
            await session.RunAsync((s, p, _, token) =>
            {
                var zeros = new byte[1024 * 1024];
                void FillTo(long end)
                {
                    while (s.Received < end) s.Feed(zeros.AsSpan(0, (int)Math.Min(zeros.Length, (end - s.Received) / 8)), p);
                }
                FillTo(1_500_000_000);
                s.Feed([1,0,0,0,0,0,0,0], p);
                FillTo(1L << 32);
                s.Feed([0,0,0,0,0,0,0,128], p);
                FillTo(count);
                stop.Cancel();
                token.ThrowIfCancellationRequested();
            }, _ => { }, stop.Token);
            var cap = LogicCapture.Open(session.StoppedFile!);
            Assert.Equal(count, cap.Count);
            Assert.Equal(new long[] { 1500000000, 1500000001, 4294967359, 4294967360 }, cap.Channel(1).Edges);
            Assert.True(new FileInfo(session.StoppedFile!).Length < 128);
            Assert.Empty(LogicCapture.Open(session.LastFile!).Channel(1).Edges);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StopKeepsDisplayedWindowInsteadOfFollowingLaterUsbPackets()
    {
        var strip = new LiveStrip(1000000, [1], 1024, 2048, 1, new uint[1024]);
        Assert.Equal(new LogicViewport(1024,2048), strip.StoppedView(3072));
        Assert.Equal(new LogicViewport(0,3072), (strip with { FullHistory = true }).StoppedView(3072));
        Assert.Equal(new LogicViewport(0,512), (strip with { First = 0 }).StoppedView(512));
    }

    [Fact]
    public async Task RollingStopsBeforeEdgeBudgetIsExceededButRecorderKeepsWriting()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (bool rolling in new[] { true, false })
            {
                var cfg = Settings with { Pins = [new(0), new(1)], Repeat = 0 };
                var session = new LogicSession(cfg, dir.FullName, rolling) { EdgeBudget = 256 };
                using var stop = new CancellationTokenSource();
                await session.RunAsync((s, p, _, token) =>
                {
                    s.Feed(Pack(2048, i => i % 2 == 0, _ => true), p);
                    if (!rolling) { stop.Cancel(); token.ThrowIfCancellationRequested(); }
                }, _ => { }, stop.Token);
                Assert.Equal(rolling, session.LimitReached);
                Assert.Equal(!rolling, session.HistoryOverflow);
                if (rolling)
                {
                    var cap = session.StoppedCapture!;
                    Assert.InRange(cap.Count, 128, 256);
                    Assert.Equal(cap.Count - 1, cap.Channel(0).Edges.Length);
                }
                else
                {
                    Assert.Equal(2, session.Saved);
                    Assert.Null(session.StoppedCapture);
                    session.ShowAll();
                    var overview = session.PausedPreview()!;
                    Assert.Equal(2048, overview.Span);
                    session.Scale = 8;
                    Assert.Equal(256, session.PausedPreview()!.Span);
                }
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task InterruptedSourceKeepsReceivedSamplesWithoutClaimingSuccess()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var session = new LogicSession(Settings, dir.FullName);
            await Assert.ThrowsAsync<IOException>(() => session.RunAsync((sampler, send, _, _) =>
            {
                sampler.Feed(Pack(2048, i => i is 100 or 256, _ => false), send);
                throw new IOException("USB disconnected");
            }, _ => { }, default));
            Assert.Equal(2048, session.StoppedCapture!.Count);
            Assert.Equal(new long[] { 100, 101, 256, 257 }, LogicCapture.Open(session.StoppedFile!).Channel(2).Edges);
            Assert.Contains("未完成", File.ReadAllText(dir.GetFiles("*.txt").Single().FullName));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CorruptSnapshotsCannotSupplyUnsortedEdgesOrUnboundedAllocations()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "sample.fbwave");
            LogicSnapshot.Save(path, new(1000000, 512, [new(0, "", false, [40, 41])], []));
            var data = File.ReadAllBytes(path);
            Array.Clear(data, data.Length - 8, 8);
            File.WriteAllBytes(path, data);
            Assert.Throws<InvalidDataException>(() => LogicCapture.Open(path));
            BitConverter.GetBytes(int.MaxValue).CopyTo(data, data.Length - 20);
            File.WriteAllBytes(path, data);
            Assert.Throws<InvalidDataException>(() => LogicCapture.Open(path));
        }
        finally { dir.Delete(true); }
    }
}
