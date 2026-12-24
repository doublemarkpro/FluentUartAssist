using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LongRecordingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fb-series-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private static LogicSampling Config(long target = 0) => new(50_000, RecordingPlan.SegmentDepth(50_000),
        [new(3), new(12)], Repeat: 0) { RecordingSamples = target };

    private static byte[] Payload(int samples, params int[] pulses)
    {
        var bytes = new byte[(samples + 63) / 64 * 16];
        for (int i = 0; i < bytes.Length; i += 16) Array.Fill(bytes, (byte)255, i + 8, 8);
        foreach (int n in pulses) bytes[n / 64 * 16 + n % 64 / 8] |= (byte)(1 << (n % 8));
        return bytes;
    }

    private async Task<LogicSession> Record(int count, params int[] pulses)
    {
        var session = new LogicSession(Config(count), _dir) { EdgeBudget = 1 };
        await session.RunAsync((s, send, tick, _) =>
        {
            var data = Payload(count + 256, pulses);
            s.Feed(data.AsSpan(0, 11), send);
            s.Feed(data.AsSpan(11), send);
            Assert.True(s.Done);
            Assert.Equal(count, s.Received);
            tick(s);
        }, _ => { }, default);
        return session;
    }

    [Fact]
    public void TimedTargetsAreNotLimitedByIntOrRingDepth()
    {
        var day = new RecordingPlan(500_000, 8, 500_000L * 86400);
        Assert.Equal(43_200_000_000, day.Samples);
        Assert.InRange(day.EstimatedBytes, day.Samples, day.Samples * 102 / 100);
        Assert.InRange(day.AvailableSeconds(day.EstimatedBytes + RecordingPlan.Reserve), 86399, 86430);
        Assert.Equal(9.54437, RecordingPlan.ReferenceDepth / 500000d / 3600, 5);
        Assert.Throws<IOException>(() => day.CheckSpace(day.EstimatedBytes, true));
        Assert.Throws<ArgumentException>(() => (Config() with { Repeat = 1 }).Validate());
        Assert.Throws<ArgumentException>(() => (Config() with { Pins = [new(1, LogicCondition.Rising)] }).Validate());
        foreach (long rate in LogicSampling.Rates)
        {
            var config = new LogicSampling(rate, RecordingPlan.SegmentDepth(rate), [new(0)], Repeat: 0)
                { RecordingSamples = rate * 72 * 3600 };
            config.Validate();
            Assert.InRange(config.Depth, 1 << 20, SampleTiming.MaxDepth);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(1001)]
    public async Task ExactEndAndContinuousViewAcrossUnalignedBoundaries(int extra)
    {
        int depth = Config().Depth, count = depth * 2 + extra;
        int[] pulses = [0, depth - 1, depth, depth + 67, count - 1];
        var session = await Record(count, pulses);
        Assert.Equal(extra == 0 ? 2 : 3, session.Saved);
        Assert.False(session.HistoryOverflow);
        Assert.Equal(extra == 0 ? depth : extra, LogicCapture.Open(session.LastFile!).Count);
        using var series = LogicSeries.Open(session.SeriesFile!);
        Assert.Equal(count, series.Count);
        Assert.False(series.Incomplete);
        foreach (var view in new LogicViewport[] { new(depth - 17, depth + 99), new(count - 113, count), new(depth - 64, depth + 64) })
        {
            var window = series.Window(view);
            var wave = window.Wave();
            var strip = series.View(view);
            Assert.Equal(view.Left, window.First);
            Assert.Equal(view.Width, window.Count);
            for (int i = 0; i < window.Count; i++)
            {
                Assert.Equal(pulses.Contains((int)view.Left + i), wave.Channel(3).High(i));
                Assert.True(wave.Channel(12).High(i));
                Assert.Equal(pulses.Contains((int)view.Left + i) ? 3u : 65538u, strip.Columns[i]);
            }
        }
    }

    [Fact]
    public void ShortPulseSurvivesFineAndCoarseOverview()
    {
        int depth = RecordingPlan.SegmentDepth(2_000_000);
        var path = Path.Combine(_dir, "test.fbseries");
        var config = new LogicSampling(2_000_000, depth, [new(2)], Repeat: 0) { RecordingSamples = 0 };
        var raw = new byte[depth / 8];
        using (var index = LogicSeries.Create(path, config))
        {
            for (int i = 0; i < 17; i++)
            {
                raw[111] = i == 9 ? (byte)2 : (byte)0;
                LogicSeries.Append(index, Path.Combine(_dir, $"test-{i + 1:D5}.dsl"), new(config.Rate, [2], [raw], depth, (long)i * depth, null), depth);
            }
        }
        using var series = LogicSeries.Open(path);
        var full = series.View(new(0, series.Count));
        Assert.True(full.Stride >= LogicSeries.Step);
        Assert.Contains(65537u, full.Columns);
        var fine = series.View(new(9L * depth, 10L * depth));
        Assert.Contains(65537u, fine.Columns);
        Assert.True(fine.Stride < LogicSeries.Step);
        var plan = new LogicPlan([new(LogicKind.Uart, 2)]);
        Assert.True(series.Count > SampleTiming.MaxDepth);
        Assert.NotNull(series.Page(new(0, series.Count)).Summary);
        var wide = series.DecoderInput(new(0, series.Count), plan);
        Assert.Equal([9L * depth + 889, 9L * depth + 890], wide.Channel(2).Edges);
        File.Delete(Path.Combine(_dir, "test-00001.dsl"));
        Assert.Throws<InvalidDataException>(() => series.Window(new(0, 128)));
        Assert.Throws<InvalidDataException>(() => series.Page(new(0, 128)));
        var zoom = new LogicViewport(9L * depth + 885, 9L * depth + 995);
        Assert.Equal(wide.Channel(2).Edges, series.Page(zoom).Detail!.Channel(2).Edges);
        Assert.Equal(wide.Channel(2).Edges, series.DecoderInput(zoom, plan).Channel(2).Edges);
        Assert.Equal(1, series.Window(new(9L * depth + 889, 9L * depth + 890)).Data[0][0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopOrDisconnectKeepsLastPartialSegment(bool disconnected)
    {
        int depth = Config().Depth;
        using var stop = new CancellationTokenSource();
        var session = new LogicSession(Config(depth * 2), _dir);
        var task = session.RunAsync((s, send, tick, t) =>
        {
            s.Feed(Payload(depth + 64, depth + 3), send);
            if (disconnected) throw new IOException("USB detached");
            stop.Cancel();
            t.ThrowIfCancellationRequested();
        }, _ => { }, stop.Token);
        if (disconnected) await Assert.ThrowsAsync<IOException>(() => task);
        else await task;
        using var series = LogicSeries.Open(session.SeriesFile!);
        Assert.Equal(depth + 64, series.Count);
        Assert.True(series.Incomplete);
        Assert.Equal(2, series.Segments);
        Assert.True(series.Window(new(depth, depth + 64)).Wave().Channel(3).High(3));
    }

    [Fact]
    public async Task JumpAndZoomOnlyReusePagesThatCanRenderTheEntireTarget()
    {
        var run = await Record(80_000, 10_010, 60_010);
        using var series = LogicSeries.Open(run.SeriesFile!);
        var full = new LogicViewport(0, series.Count);
        var overview = series.View(full);
        var first = new LogicViewport(10_000, 10_500);
        var page = series.Page(first);
        Assert.Same(page, SeriesPage.Cached(first.Zoom(series.Count, .5, -120), page, overview));

        // Crossing even one boundary needs a new page, including a jump to a
        // frame with exactly the same duration as the previous one.
        var next = new LogicViewport(60_000, 60_500);
        Assert.Null(SeriesPage.Cached(next, page, overview));
        Assert.Null(SeriesPage.Cached(new(page.Range.Left, page.Range.Right + 1), page, overview));
        Assert.Null(SeriesPage.Cached(full, page, overview));
        var loaded = series.Page(next);
        Assert.Same(loaded, SeriesPage.Cached(next, loaded, overview));
        Assert.Equal([60_010L, 60_011L], loaded.Detail!.Channel(3).Edges);
    }

    [Fact]
    public void FullOverviewIsNeverStretchedIntoAnUnloadedWindow()
    {
        var full = new LogicViewport(0, 4L * SampleTiming.MaxDepth);
        var overview = new LiveStrip(1_000_000, [1], 0, full.Right, full.Width / 2, [1, 65537]) { FullHistory = true };
        var page = SeriesPage.Cached(full, null, overview);
        Assert.Same(overview, page!.Summary);
        Assert.Same(page, SeriesPage.Cached(full, page, overview));
        Assert.Null(SeriesPage.Cached(full.Zoom(full.Width, .5, 120), page, overview));
        Assert.Null(SeriesPage.Cached(new(1000, 1503), page, overview));
    }

    [Fact]
    public async Task PageAndPulseUseAbsolutePositionsEvenWhenEdgesStraddleFiles()
    {
        int split = Config().Depth;
        var run = await Record(split + 5000, split - 1, split, split + 1, split + 11, split + 12);
        using var series = LogicSeries.Open(run.SeriesFile!);
        var timeline = series.Timeline();
        Assert.Equal(series.Count, timeline.Count);
        Assert.Equal([3, 12], timeline.Channels.Select(c => c.Id));
        Assert.True(series.Active(3));
        Assert.False(series.Active(12));
        var view = new LogicViewport(split - 50, split + 50);
        var page = series.Page(view);
        Assert.True(page.Covers(new(split - 20, split + 16)));
        Assert.False(page.Covers(new(0, 100)));
        var line = page.Detail!.Channel(3);
        Assert.Equal([split - 1L, split + 2L, split + 11L, split + 13L], line.Edges);
        var marks = TimeMarkers.Empty.Add(view.Snap(split, 2, [line])).Add(split + 2);
        Assert.Equal(split - 1, marks.Sample(1));
        Assert.Equal(3, marks.Sample(2) - marks.Sample(1));
        Assert.Equal(split - 1, series.AdjacentEdge(3, split, false));
        Assert.Equal(split + 2, series.AdjacentEdge(3, split, true));
        Assert.Equal(split + 2, series.AdjacentEdge(3, split + 11, false));
        Assert.Null(series.AdjacentEdge(3, split + 13, true));
        Assert.Null(series.Pulse(12, split));
        Assert.Null(series.Pulse(3, 0));
        Assert.Null(series.Pulse(3, split + 14));
        foreach (long sample in line.Edges.SelectMany(t => new[] { t - 1, t, t + 1 }))
            foreach (bool flip in new[] { false, true })
                Assert.Equal(LogicPulse.At(line, sample, flip), series.Pulse(3, sample, flip));
        Assert.Equal(new LogicPulse(3, split - 1, split + 2, true, 9), series.Pulse(3, split));
    }

    [Fact]
    public async Task IdleSegmentsAndPartialWordsDoNotTruncateAPulseOrInventEdges()
    {
        int d = Config().Depth;
        var run = await Record(d * 4 + 5, d - 1, d * 3, d * 4 + 4);
        using var series = LogicSeries.Open(run.SeriesFile!);
        var pulse = series.Pulse(3, d * 2);
        Assert.Equal(new LogicPulse(3, d, d * 3, false, 1), pulse);
        Assert.Equal(d, series.AdjacentEdge(3, d * 3, false));
        Assert.Equal(d * 3, series.AdjacentEdge(3, d, true));
        Assert.Null(series.Pulse(3, series.Count - 1));
        Assert.Null(series.Pulse(3, series.Count));
        var detail = series.Page(new(d * 2, d * 2 + 15)).Detail!;
        Assert.Empty(detail.Channel(3).Edges);
        Assert.True(detail.Channel(12).Initial);
        Assert.False(detail.Channel(3).Initial);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => series.Page(new(0, 50), cancel.Token));
        Assert.Throws<OperationCanceledException>(() => series.Pulse(3, d, token: cancel.Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => series.Page(new(1, series.Count + 1)));
    }

    [Fact]
    public async Task DecoderReadsSelectedLinesAndCurrentWindowWithAStartBitExactlyAtLeft()
    {
        int split = Config().Depth;
        int start = split - 30;
        var raw = Payload(split + 500);
        // CH12 is idle high. Put one UART byte on each side of the selected one.
        void Byte(int at, int value)
        {
            for (int i = 0; i < 90; i++)
            {
                if (i >= 10 && (value & (1 << (i / 10 - 1))) != 0) continue;
                int t = at + i;
                raw[t / 64 * 16 + 8 + t % 64 / 8] &= (byte)~(1 << (t % 8));
            }
        }
        Byte(start - 200, 65);
        Byte(start, 66);
        Byte(start + 200, 67);
        var session = new LogicSession(Config(split + 500), _dir);
        await session.RunAsync((s, send, _, _) => s.Feed(raw, send), _ => { }, default);
        using var series = LogicSeries.Open(session.SeriesFile!);
        var plan = new LogicPlan([new(LogicKind.Uart, 12, Baud: 5000)]);
        var view = new LogicViewport(start, start + 200);
        var input = series.DecoderInput(view, plan);
        Assert.Equal(12, Assert.Single(input.Channels).Id);
        Assert.Equal(start, input.Channel(12).Edges.First());
        Assert.All(input.Channel(12).Edges, t => Assert.InRange(t, view.Left, view.Right - 1));
        Assert.Equal(view.Right, input.Count);
        var report = new LogicReport(input, plan, []).Decode();
        var frame = Assert.Single(report.Filter(view.Left, view.Right, -1, false, ""));
        Assert.Equal(start, frame.Start);
        Assert.Equal(start + 100, frame.End);
        Assert.Equal([66], frame.Bytes);
        Assert.Empty(LogicDecoder.Decode(series.DecoderInput(new(start, start + 91), plan), plan));
        var next = series.DecoderInput(new(start + 150, start + 350), plan);
        Assert.Equal([67], Assert.Single(LogicDecoder.Decode(next, plan)).Bytes);
        var entire = new LogicViewport(start - 200, start + 300);
        var context = LogicPackets.Context(series.Timeline(), series, report, new(), view, view, entire, default);
        Assert.Equal([65, 66, 67], context.Frames.SelectMany(f => f.Bytes));
        var earlier = new LogicViewport(start - 200, start - 90);
        var separate = LogicPackets.Context(series.Timeline(), series, report, new(), view, view, earlier, default);
        Assert.Equal([65, 66], separate.Frames.SelectMany(f => f.Bytes));
        Assert.Equal(start, frame.Start);
        Assert.Throws<OperationCanceledException>(() => series.DecoderInput(view, plan, new(true)));
    }

    [Fact]
    public async Task DenseOverviewFallsBackToLevelBinsAndZoomRestoresRawTransitions()
    {
        int count = Config().Depth;
        var raw = Payload(count);
        for (int i = 0; i < raw.Length; i += 16) Array.Fill(raw, (byte)0x55, i, 8);
        var session = new LogicSession(Config(count), _dir);
        await session.RunAsync((s, send, _, _) => s.Feed(raw, send), _ => { }, default);
        using var series = LogicSeries.Open(session.SeriesFile!);
        var all = new LogicViewport(0, count);
        var page = series.Page(all);
        Assert.Null(page.Detail);
        Assert.NotNull(page.Summary);
        var pixels = new uint[80 * 12];
        page.Summary.DrawLane(all, 3, false, pixels, 80, 1, 5);
        Assert.All(pixels, p => Assert.Equal(5u, p));
        page.Summary.DrawLane(all, 12, true, pixels, 80, 1, 5);
        Assert.All(pixels.Take(80 * 11), p => Assert.Equal(0u, p));
        Assert.All(pixels.TakeLast(80), p => Assert.Equal(5u, p));
        page.Summary.DrawActivity([12], pixels, 80, 1, 5);
        Assert.All(pixels.Take(80 * 11), p => Assert.Equal(0u, p));
        page.Summary.DrawActivity([3], pixels, 80, 1, 5);
        Assert.Contains(5u, pixels.Take(80));
        var zoom = new LogicViewport(65421, 65594);
        Assert.False(page.Covers(zoom));
        var line = series.Page(zoom).Detail!.Channel(3);
        Assert.Equal(LogicPulse.At(line, 65535), series.Pulse(3, 65535));
        Assert.Equal(2049, series.ProbeInput(all, 3).Channel(3).Edges.Length);
    }

    [Fact]
    public async Task UnalignedDecoderAndHoverReadsMatchAContinuousCapture()
    {
        int d = Config().Depth;
        var random = new Random(2111);
        int count = d + 401;
        var samples = Enumerable.Range(0, 90).Select(_ => random.Next(d - 500, count)).Distinct().ToArray();
        using var series = LogicSeries.Open((await Record(count, samples)).SeriesFile!);
        var original = series.Window(new(0, count)).Wave().Channel(3);
        var plan = new LogicPlan([new(LogicKind.Uart, 3)]);
        for (int i = 0; i < 40; i++)
        {
            long first = random.Next(d - 450, count - 2), end = random.Next((int)first + 1, count + 1);
            var line = series.DecoderInput(new(first, end), plan).Channel(3);
            Assert.Equal(original.Edges.Where(t => t >= first && t < end), line.Edges);
            Assert.Equal(original.High(first), line.High(first));
            Assert.Equal(original.High(end - 1), line.High(end - 1));
            Assert.Equal(LogicPulse.At(original, first), series.Pulse(3, first));
            Assert.Equal(original.AdjacentEdge(first, false), series.AdjacentEdge(3, first, false));
            Assert.Equal(original.AdjacentEdge(first, true), series.AdjacentEdge(3, first, true));
        }
    }

    [Fact]
    public void StreamQueueAbsorbsTenSecondsAtHighRatesWithinItsMemoryBudget()
    {
        var plan = new RecordingPlan(50_000_000, 6, 30_000_000_000);
        Assert.Equal(15, plan.QueueCapacity(1L << 30));
        Assert.Equal(2, plan.QueueCapacity(0));
        Assert.Equal(5, plan.QueueCapacity(120L << 20));
        foreach (var (rate, channels) in new[] { (20_000_000, 16), (25_000_000, 12), (50_000_000, 6), (100_000_000, 3) })
        {
            var stream = new RecordingPlan(rate, channels, 0);
            int n = stream.QueueCapacity(long.MaxValue);
            Assert.InRange((long)n * stream.Depth * channels / 8, 1, 384L << 20);
            Assert.True((long)n * stream.Depth >= rate * 10L);
        }
    }

    [Theory]
    [InlineData(34)] // The rejected frame was the final one: drain and report completion.
    [InlineData(35)] // Further input would be lost: stop USB immediately and preserve all 34.
    public async Task SaturatedWriterDrainsTheLastReceivedSegmentAfterSourceStops(int target)
    {
        int depth = Config().Depth, checks = 0;
        using var busy = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var session = new LogicSession(Config((long)depth * target), _dir)
        {
            Disk = _ =>
            {
                if (Interlocked.Increment(ref checks) == 2)
                {
                    busy.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                }
                return new(1L << 35, 1L << 34);
            }
        };
        var run = session.RunAsync((s, send, _, _) =>
        {
            try
            {
                var bytes = Payload(depth);
                s.Feed(bytes, send);
                Assert.True(busy.Wait(TimeSpan.FromSeconds(10)));
                for (int i = 0; i < 32; i++) s.Feed(bytes, send);
                s.Feed(Payload(depth, 9, depth - 2), send);
            }
            finally { release.Set(); }
        }, _ => { }, default);
        if (target == 34) await run;
        else Assert.Contains("记录队列已满", (await Assert.ThrowsAsync<IOException>(() => run)).Message);
        using var series = LogicSeries.Open(session.SeriesFile!);
        Assert.Equal(34, session.Saved);
        Assert.Equal(34L * depth, series.Count);
        Assert.Equal(target > 34, series.Incomplete);
        var tail = series.Window(new(series.Count - depth, series.Count)).Wave();
        Assert.Equal(new long[] { 9, 10, depth - 2, depth - 1 }, tail.Channel(3).Edges);
        string log = File.ReadAllText(session.Journal!);
        Assert.Contains("写入队列峰值 32/32 段", log);
        Assert.Contains(target == 34 ? "已完成" : "未完成", log);
        Assert.Equal(34, Assert.Single(LogicRecording.Scan(_dir)).Parts);
    }

    [Fact]
    public async Task LowSpacePreflightBlocksUsbAndMidstreamFailureKeepsCommittedSegments()
    {
        int depth = Config().Depth, calls = 0;
        var first = new LogicSession(Config(depth), _dir) { Disk = _ => new(1000, 1) };
        await Assert.ThrowsAsync<IOException>(() => first.RunAsync((_, _, _, _) => calls++, _ => { }, default));
        Assert.Equal(0, calls);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
        var second = new LogicSession(Config(depth * 2), _dir)
        {
            Disk = _ => ++calls < 3 ? new(1L << 35, 1L << 34) : new(1000, 1)
        };
        await Assert.ThrowsAsync<IOException>(() => second.RunAsync((s, send, _, _) =>
            s.Feed(Payload(depth * 2), send), _ => { }, default));
        using var series = LogicSeries.Open(second.SeriesFile!);
        Assert.Equal(depth, series.Count);
        Assert.True(series.Incomplete);
    }

    [Fact]
    public void DurationPresetsAreIndependentOfTheFixedSampleCount()
    {
        var choices = RecordingPlan.Choices();
        Assert.Equal(0, choices[0].Seconds);
        Assert.Equal(RecordingPlan.Custom, choices[1].Seconds);
        var seconds = choices.Skip(2).Select(c => c.Seconds).ToArray();
        Assert.Equal(seconds.OrderDescending(), seconds);
        Assert.Contains(86400, seconds);
        Assert.Contains(72 * 3600, seconds);
        Assert.DoesNotContain(RecordingPlan.Reference, seconds);
        Assert.Equal($"{9.54:0.00} h", RecordingPlan.ReferenceDuration(500_000));
    }

    [Fact]
    public async Task TruncatedIndexTailStillOpensOnlyCommittedData()
    {
        int depth = Config().Depth;
        var session = await Record(depth + 101);
        using (var file = File.OpenWrite(session.SeriesFile!)) file.SetLength(file.Length - 1);
        using var series = LogicSeries.Open(session.SeriesFile!);
        Assert.Equal(depth, series.Count);
        Assert.True(series.Incomplete);
        Assert.Throws<ArgumentOutOfRangeException>(() => series.View(new(0, depth + 1)));
    }

    [Fact]
    public async Task LegacyCleanupOnlyFollowsGeneratedFileNames()
    {
        var session = new LogicSession(new(1_000_000, 2048, [new(3), new(12)]), _dir);
        await session.RunAsync((s, send, _, _) => s.Feed(Payload(2048), send), _ => { }, default);
        var mine = Path.Combine(_dir, "user.dsl");
        var copy = session.Journal![..^4] + "-00005.dsl";
        File.WriteAllText(mine, "mine");
        File.WriteAllText(copy, "copied");
        File.AppendAllText(session.Journal!, "user.dsl\t0\t2048\t-\n");
        var record = Assert.Single(LogicRecording.Scan(_dir));
        Assert.Equal(session.LastFile, record.Wave);
        record.Delete();
        Assert.False(File.Exists(session.LastFile));
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.Equal("copied", File.ReadAllText(copy));
    }

    [Fact]
    public async Task ExportWindowAcrossFilesCanBeLoadedWithoutTheSeries()
    {
        int depth = Config().Depth;
        var session = await Record(depth + 500, depth - 1, depth, depth + 4);
        string path = Path.Combine(_dir, "export.dsl");
        File.WriteAllBytes(path, []);
        using (var series = LogicSeries.Open(session.SeriesFile!))
        {
            var window = series.Window(new(depth - 5, depth + 50));
            Assert.Throws<IOException>(() => window.Save(path));
            window.Save(path, overwrite: true);
        }
        Assert.Single(LogicRecording.Scan(_dir)).Delete();
        var capture = LogicCapture.Open(path);
        Assert.Equal(55, capture.Count);
        Assert.Equal([4L, 6L, 9L, 10L], capture.Channel(3).Edges);
    }

    [Fact]
    public void StorageBudgetAndDslPredictionDoNotUseTheSameSize()
    {
        var plan = new RecordingPlan(500_000, 6, 300_000_000);
        Assert.InRange(plan.EstimatedBytes / 1048576d, 215.48, 215.50);
        var ratio = new DslSizeReference(plan.Rate, 63, 150_000_000, 1_000_000);
        Assert.Equal(2_000_000, ratio.Predict(plan, 63));
        Assert.Null(ratio.Predict(plan with { Samples = 0 }, 63));
        Assert.Null(ratio.Predict(plan with { Rate = 1_000_000 }, 63));
        Assert.Null(ratio.Predict(plan, 126));
        Assert.Null((ratio with { Samples = 0 }).Predict(plan, 63));
        Assert.Throws<IOException>(() => plan.CheckSpace(RecordingPlan.Reserve + 2_000_000, true));
    }

    [Fact]
    public async Task FullExportMatchesEverySampleAndOnlyRemovesGeneratedFiles()
    {
        int depth = Config().Depth;
        int count = LogicDsl.BlockSamples + 130;
        var session = await Record(count, 1, depth, LogicDsl.BlockSamples - 1, LogicDsl.BlockSamples + 2, count - 1);
        string dir = Path.GetDirectoryName(session.SeriesFile!)!;
        string path = Path.Combine(dir, "shared.dsl");
        LogicRecording cache;
        using (var series = LogicSeries.Open(session.SeriesFile!))
        {
            Assert.Equal(Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length), series.StorageBytes);
            Assert.Equal(Directory.GetFiles(dir, "*.dsl").Sum(f => new FileInfo(f).Length), session.SegmentBytes);
            cache = LogicRecording.StreamCache(series);
            long estimate = LogicDsl.EstimateBytes(series);
            LogicDsl.Save(path, series, new(0, count));
            using var file = File.OpenRead(path);
            Assert.InRange(estimate, file.Length - 100, file.Length + 100);
            var saved = LogicDsl.VerifyFullExport(file, series);
            Assert.Equal(count, saved.Count);
            Assert.True(saved.Channel(3).High(count - 1));
            Assert.True(saved.Channel(12).Initial);
            Assert.Throws<IOException>(cache.Delete);
        }
        cache.Delete();
        Assert.Equal(path, Assert.Single(Directory.GetFiles(dir)));
        Assert.Equal(count, LogicCapture.Open(path).Count);
    }

    [Fact]
    public async Task VerificationRejectsPartialAndDifferentWaveformsEvenWhenEdgeCountsMatch()
    {
        var session = await Record(1029, 99);
        using var series = LogicSeries.Open(session.SeriesFile!);
        string path = Path.Combine(_dir, "test.dsl");
        LogicDsl.Save(path, series, new(0, 1000));
        using (var partial = File.OpenRead(path))
            Assert.Throws<InvalidDataException>(() => LogicDsl.VerifyFullExport(partial, series));
        var wrong = series.Window(new(0, series.Count));
        wrong.Data[0][12] ^= 0x18; // move the pulse from sample 99 to 100
        wrong.Save(path, true);
        using var changed = File.OpenRead(path);
        Assert.Throws<InvalidDataException>(() => LogicDsl.VerifyFullExport(changed, series));
        Assert.True(File.Exists(session.LastFile));
    }

    [Fact]
    public async Task CanceledChecksAndModifiedJournalsKeepTheCache()
    {
        var session = await Record(3200, 112);
        using var series = LogicSeries.Open(session.SeriesFile!);
        var canceled = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => LogicDsl.EstimateBytes(series, canceled));
        Assert.Throws<OperationCanceledException>(() => LogicRecording.StreamCache(series, canceled));
        string path = Path.Combine(_dir, "test.dsl");
        LogicDsl.Save(path, series, new(0, series.Count));
        using var export = File.OpenRead(path);
        Assert.Throws<OperationCanceledException>(() => LogicDsl.VerifyFullExport(export, series, token: canceled));
        File.AppendAllText(session.Journal!, "未完成\n");
        Assert.Throws<IOException>(() => LogicRecording.StreamCache(series));
        Assert.True(File.Exists(session.LastFile));
    }

    [Fact]
    public async Task CleanupPreservesUnrelatedFilesAndRefusesActiveOrModifiedSeries()
    {
        var session = await Record(1029, 99);
        var other = Path.Combine(Path.GetDirectoryName(session.SeriesFile!)!, "mine.dsl");
        File.WriteAllText(other, "test");
        File.AppendAllText(session.Journal!, "../mine.dsl\t0\t10\t-\n");
        var record = Assert.Single(LogicRecording.Scan(_dir));
        Assert.Equal(session.SeriesFile, record.Wave);
        Assert.True(record.Contains(session.LastFile));
        using (var open = LogicSeries.Open(record.Wave!))
            Assert.Throws<IOException>(record.Delete);
        File.AppendAllText(session.Journal!, "changed");
        Assert.Throws<IOException>(record.Delete);
        Assert.True(File.Exists(session.LastFile));
        Assert.Single(LogicRecording.Scan(_dir)).Delete();
        Assert.Equal("test", File.ReadAllText(other));
        Assert.False(File.Exists(session.LastFile));
        Assert.False(File.Exists(session.SeriesFile));
        Assert.Empty(LogicRecording.Scan(_dir));
    }
}
