using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class ReplayTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("bench-replay-");
    public void Dispose() => _dir.Delete(true);
    private string FileOf(string name) => Path.Combine(_dir.FullName, name);
    private static readonly long Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static BenchEvent Entry(double ms, BenchSource source = BenchSource.Serial) =>
        new(Start + (long)(ms * 10000), source, Direction.RX, "demo", [0, 0x41, 13, 10, 255]);

    [Fact]
    public void RelativeClocksPreservePcDelayAndTranslateMeasuredEvent()
    {
        var capture = new BenchReplay([Entry(312, BenchSource.Network), Entry(300), Entry(321)]);
        var axis = new BenchAlignment(8, 8, 4.5, .13);
        var events = capture.Map(axis);
        Assert.Equal(new double[] { -8, 4, 13 }, events.Select(r => r.Ms));
        Assert.Equal(8500L, axis.Sample(events[1].Ms, 1000000, 9000));
        Assert.Equal(134, axis.Position(events[1].Ms, .001, 300));
        Assert.Null(axis.Sample(-8, 1000000, 9000));
        Assert.Null(axis.Sample(4.5, 1000000, 9000));
        Assert.Null(axis.Position(171, .001, 300));
        Assert.Equal(12, axis.Local(BenchSource.Network, 4));
        Assert.Equal(1, ReplayPoint.LowerBound(events, 4));
        Assert.Equal(3, ReplayPoint.LowerBound(events, 14));
    }

    [Fact]
    public void FractionalReferenceDoesNotSelectPreviousLogicSample()
    {
        var axis = new BenchAlignment(LogicMs: .3);
        Assert.Equal(100L, axis.Sample(-.2, 1_000_000, 200));
        Assert.Equal(99L, axis.Sample(-.20001, 1_000_000, 200));
        Assert.Equal(199L, axis.Sample(-.100000000001, 1_000_000, 200));
        Assert.Null(axis.Sample(.2, 1_000_000, 200));
    }

    [Fact]
    public void IndependentLogOffsetsAndEqualTimesRetainStableOrder()
    {
        var capture = new BenchReplay([Entry(1), Entry(1.5, BenchSource.Network), Entry(2)]);
        var events = capture.Map(new(0, .5));
        Assert.Equal(new double[] { 0, 0, 1 }, events.Select(r => r.Ms));
        Assert.Equal(BenchSource.Serial, events[0].Entry.Source);
        Assert.Equal(0, ReplayPoint.LowerBound(events, 0));
        Assert.Throws<InvalidDataException>(() => capture.Map(new(double.PositiveInfinity)));
    }

    [Fact]
    public void JournalPreservesBytesTicksControlCharactersAndStatus()
    {
        var path = FileOf("traffic.fblog");
        var message = new BenchEvent(Start + 1, BenchSource.Network, null, "topic/温度", [], "已连接");
        new BenchReplay([message, Entry(0)]).Save(path);
        var data = BenchReplay.Read(path);
        Assert.Equal(Start + 1, data.Events[1].UtcTicks);
        Assert.Equal(Entry(0).Bytes, data.Events[0].Bytes);
        Assert.Equal("topic/温度", data.Events[1].Endpoint);
        Assert.Equal("已连接", data.Events[1].Note);
        Assert.Null(data.Events[1].Direction);
        Assert.True(data.Events[0].Matches("0D 0a", 0));
        Assert.True(data.Events[1].Matches("温度", 2));
        Assert.Equal(.0001, data.Duration);
        Assert.Throws<IOException>(() => data.Save(path, false));
    }

    [Fact]
    public void RejectInvalidSourcesAndDamagedJournal()
    {
        Assert.Throws<InvalidDataException>(() => new BenchReplay([Entry(0, BenchSource.Power)]));
        var path = FileOf("bad.fblog");
        new BenchReplay([Entry(0)]).Save(path);
        var data = File.ReadAllBytes(path);
        File.WriteAllBytes(path, data[..^1]);
        Assert.Throws<InvalidDataException>(() => BenchReplay.Read(path));
        File.WriteAllBytes(path, [.. data, 0]);
        Assert.Throws<InvalidDataException>(() => BenchReplay.Read(path));
        File.WriteAllBytes(path, [0, 0, 0, 0]);
        Assert.Throws<InvalidDataException>(() => BenchReplay.Read(path));
    }

    [Fact]
    public async Task ExistingSerialExportCanBeOpenedWithoutGuessingEncoding()
    {
        var file = FileOf("uart.txt");
        var log = new TrafficLog();
        log.Append(Direction.TX, "中文\r\n"u8);
        log.Append(Direction.RX, [0x01, 0x23]);
        foreach (var format in new[] { WireFormat.Text, WireFormat.Hex })
        {
            await using (var output = File.Create(file))
                await TrafficLog.ExportAsync(output, log.Read().Entries, format, false);
            var entries = BenchReplay.Import(file, format == WireFormat.Hex).Events;
            Assert.Equal(2, entries.Length);
            Assert.Equal(Direction.TX, entries[0].Direction);
            if (format == WireFormat.Hex) Assert.Equal("中文\r\n"u8.ToArray(), entries[0].Bytes);
            else Assert.Equal(@"中文\r\n", entries[0].Note);
        }
        File.WriteAllText(file, "no timestamp");
        Assert.Throws<InvalidDataException>(() => BenchReplay.Import(file, false));
    }

    [Fact]
    public async Task JointRecordingReadsRealLoopbackBeforeDisplayAndStopsIndependently()
    {
        var log = new TrafficLog(1);
        var recorder = new BenchRecorder();
        using var stop = new CancellationTokenSource(10000);
        var ct = stop.Token;
        var server = new NetworkSession(new(NetworkMode.Server, "", 0), ct, recorder);
        await server.Ready;
        var client = new NetworkSession(new(NetworkMode.Client, "127.0.0.1", server.Local!.Port), ct);
        try
        {
            await client.Ready;
            log.Append(Direction.TX, [7]);
            recorder.Start(log);
            log.Append(Direction.TX, [1]);
            await client.SendAsync([0, 2, 3]);
            while (server.Received < 3) await Task.Delay(10, ct);
            server.Drain();
            log.Append(Direction.RX, [4]);
            var result = recorder.Stop();
            log.Append(Direction.TX, [8]);
            Assert.Equal(2, result.Events.Count(x => x.Source == BenchSource.Serial));
            Assert.Equal(new byte[] { 0, 2, 3 }, result.Events.Where(x => x.Source == BenchSource.Network).SelectMany(x => x.Bytes));
            recorder.Start(log);
            Assert.Empty(recorder.Stop().Events);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(server.Completion, client.Completion).WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public void WorkspaceReferencesSeparateLogsAndSupportsNoInstruments()
    {
        var profile = new BenchConnection(new("COM5"), Charset.Gbk, Charset.Utf8, default, false,
            NetworkMode.Client, "127.0.0.1", 8080, "127.0.0.1", 0, false, 0, 1);
        var set = new BenchWorkspace(profile, [new("main", -40, 20, 980, 720)], "JointLayout", null, false, false,
            380, FileOf("local.fblog"), new(), false, 0, 500, 18, -1, 1, 2);
        var project = new BenchProject(null, null, null, false, false, 2, set);
        string path = FileOf("review.fbproj");
        File.WriteAllText(set.LogFile!, "secret-payload");
        project.Save(path);
        string json = File.ReadAllText(path);
        Assert.DoesNotContain("secret-payload", json);
        Assert.DoesNotContain("Password", json);
        Assert.DoesNotContain(_dir.Name, json);
        var restored = BenchProject.Read(path).Workspace!;
        Assert.Equal(set.LogFile, restored.LogFile);
        Assert.Equal(profile, restored.Connection);
        Assert.Equal(set.Windows, restored.Windows);
        Assert.Equal(set.Cursor, restored.Cursor);
        Assert.Throws<InvalidDataException>(() => (project with { Workspace = set with { LogFile = FileOf("wrong.exe") } }).Save(path));
        Assert.Throws<InvalidDataException>(() => (set with { End = double.NaN }).Validate());
        Assert.Throws<InvalidDataException>(() => (set with { Connection = profile with { Port = -1 } }).Validate());
        Assert.Throws<InvalidDataException>(() => (project with { Version = 1 }).Save(path));
    }
}
