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
        File.Delete(Path.Combine(_dir, "test-00001.dsl"));
        Assert.Throws<InvalidDataException>(() => series.Window(new(0, 128)));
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
    public void DurationPresetsFollowTheRateAndStayInDescendingOrder()
    {
        foreach (long rate in LogicSampling.Rates)
        {
            var choices = RecordingPlan.Choices(rate);
            Assert.Equal(0, choices[0].Seconds);
            Assert.Equal(RecordingPlan.Custom, choices[1].Seconds);
            var sizes = choices.Skip(2).Select(c => c.Seconds == RecordingPlan.Reference ?
                RecordingPlan.ReferenceDepth : c.Seconds * rate).ToArray();
            Assert.Equal(sizes.OrderDescending(), sizes);
            Assert.Contains(rate * 86400, sizes);
            Assert.Contains(rate * 72 * 3600, sizes);
        }
        Assert.Contains(RecordingPlan.Choices(500000), c => c.Seconds == RecordingPlan.Reference &&
            c.Label.StartsWith($"{9.54:0.00} h"));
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
