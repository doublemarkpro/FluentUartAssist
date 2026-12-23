using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class BenchTests
{
    [Theory]
    [InlineData(1_000_000, .01, 250, 2)]
    [InlineData(24_000_000, .0001, 1250, .1)]
    [InlineData(500_000_000, .000002, 0, 0)]
    public void BothClocksShareAnAnchor(long rate, double interval, int ms, double seconds)
    {
        var clock = new BenchTimeline(rate, rate * 3, interval, 50000, new(ms, seconds));
        long origin = rate * ms / 1000;
        int marker = (int)Math.Round(seconds / interval);
        Assert.Equal(marker, clock.Marker(origin));
        Assert.Equal(origin, clock.Cursor(marker));
        Assert.Equal(seconds, clock.PowerSeconds(origin), 10);
        long sample = origin + (long)Math.Round(32 * interval * rate);
        Assert.Equal(marker + 32, clock.Marker(sample));
        Assert.Equal(sample, clock.Cursor(marker + 32));
        Assert.Equal((marker, marker + 32), clock.PowerRange(sample, origin));
        Assert.Equal(new LogicViewport(origin, sample), clock.LogicRange(marker, marker + 32));
    }

    [Fact]
    public void PartialOverlapAndSparseSamplesDoNotInventMeasurements()
    {
        var t = new BenchTimeline(1000, 5000, .1, 11, new(2000, 0));
        Assert.Null(t.PowerRange(0, 1999));
        Assert.Null(t.PowerRange(3001, 4500));
        Assert.Null(t.PowerRange(2010, 2090));
        Assert.Equal((0, 2), t.PowerRange(0, 2200));
        Assert.Equal((10, 10), t.PowerRange(2999, 5000));
        Assert.Null(t.Marker(1999));
        Assert.Null(t.Marker(3001));
        Assert.Equal(1, t.Marker(2090));
        Assert.Null(t.Cursor(11));
        var u = new BenchTimeline(1000, 500, .1, 100, new(0, 2));
        Assert.Null(u.Cursor(19));
        Assert.Null(u.Cursor(26));
        Assert.Null(u.Marker(-1));
        Assert.Null(u.Marker(501));
        Assert.Null(u.PowerRange(-500, -1));
        Assert.Null(u.LogicRange(100, 102));
        Assert.Null(u.LogicRange(0, 19));
        Assert.Null(u.LogicRange(26, 99));
        Assert.Equal(new LogicViewport(0, 200), u.LogicRange(0, 22));
        Assert.Equal(new LogicViewport(0, 200), u.LogicRange(22, 0));
        Assert.Equal(new LogicViewport(200, 500), u.LogicRange(22, 90));
    }

    [Fact]
    public void ZoomAndPanKeepTheSameOffset()
    {
        var t = new BenchTimeline(10000, 60000, .01, 900, new(500, 1));
        var view = new LogicViewport(0, 60000).Zoom(t.Samples, .25, 120);
        Assert.Equal((100, 500), t.PowerRange(view.Left, view.Right));
        view = LogicViewport.Fit(t.Samples, view.Right, view.Width);
        Assert.Equal((250, 650), t.PowerRange(view.Left, view.Right));
        Assert.Equal(view, t.LogicRange(250, 650));
    }

    [Fact]
    public void OnlyPointIsBothFirstAndLast()
    {
        var t = new BenchTimeline(10, 10, .01, 1, new(100, 0));
        Assert.Equal((0, 0), t.PowerRange(1, 1));
        Assert.Equal(1L, t.Cursor(0));
        Assert.Null(t.Marker(2));
        Assert.NotNull(t.LogicRange(0, 0));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1001, 0)]
    [InlineData(0, -1)]
    [InlineData(0, .11)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void RejectInvalidReference(double ms, double s) =>
        Assert.Throws<ArgumentException>(() => new BenchTimeline(100, 100, .01, 11, new(ms, s)));

    private static readonly LogicSetup Setup = new("input.dsl", 1_000_000, 10000,
        [new LogicBus(LogicKind.Uart, 0)], [0], 50, 8000, 150, 4000, 100, 5000, true, WireDisplay.Hex);

    [Fact]
    public void WaveformOnlyProjectRetainsPendingSettingsWithoutRunningThem()
    {
        var capture = new LogicCapture(Setup.Rate, Setup.Count, [new(0, "", true, [10, 20])], []);
        var saved = Setup with { Pending = true, Decoders = [new(LogicKind.Uart, 0, Baud: 400000)] };
        var pending = saved.Decode(capture, null, default);
        Assert.True(pending.Pending);
        Assert.Null(pending.Failure);
        var trial = pending.Decode();
        Assert.Null(trial.Failure);
        Assert.Contains("低采样试解", trial.TrialNotice);
        var tooFast = saved with { Decoders = [new(LogicKind.Uart, 0, Baud: 500001)] };
        Assert.Contains("采样率", tooFast.Decode(capture, null, default).Decode().Failure);
        var cleared = (Setup with { Decoders = [] }).Decode(capture, null, default);
        Assert.True(cleared.Pending);
        Assert.Empty(cleared.Plan.Buses);
        Assert.Throws<ArgumentException>(() => (saved with { Decoders = [new(LogicKind.Uart, 7)] }).Decode(capture, null, default));
    }

    [Fact]
    public void ProjectReferencesFilesInsteadOfEmbeddingTheirContents()
    {
        var dir = Directory.CreateTempSubdirectory();
        string PathOf(string name) => Path.Combine(dir.FullName, name);
        try
        {
            var logic = Setup with { File = PathOf("input.dsl"), ProtocolFile = PathOf("local.fuaprotocol"), Mixed = true,
                Decoders = [Setup.Decoders[0] with { TextEncoding = LogicEncoding.Gbk }], ChannelOrder = [5, 0, 2],
                Presentation = new([new(5, "触发信号", 0x008366, 95)], .73,
                    TimeMarkers.Empty.Add(5).Add(15).Add(1250).SetDistance(new(1, 3))) };
            var power = new PowerSetup(PathOf("meter.dlog"), 101, .01, "test", ["hide"], 0, 100, 10, 11, 1, false, 0, null);
            var project = new BenchProject(logic, power, new(1, .1), false, true);
            var path = PathOf("review.fbproj");
            File.WriteAllText(logic.ProtocolFile, "unshared");
            File.WriteAllText(logic.File, "unshared");
            File.WriteAllText(power.File, "unshared");
            project.Save(path);
            var json = File.ReadAllText(path);
            Assert.DoesNotContain("unshared", json);
            Assert.DoesNotContain(dir.Name, json);
            var copy = BenchProject.Read(path);
            Assert.Equal(project.Reference, copy.Reference);
            Assert.Equal(logic.Decoders, copy.Logic!.Decoders);
            Assert.Equal(logic.ChannelOrder, copy.Logic.ChannelOrder);
            Assert.Equal(logic.Presentation.Channels, copy.Logic.Presentation!.Channels);
            Assert.Equal(.73, copy.Logic.Presentation.Split);
            Assert.Equal(1245, copy.Logic.Presentation.Markers.Delta);
            Assert.Equal(4, copy.Logic.Presentation.Markers.NextId);
            Assert.Equal(logic.Presentation.Markers.Groups, copy.Logic.Presentation.Markers.Groups);
            Assert.Equal(logic.ProtocolFile, copy.Logic.ProtocolFile);
            Assert.Equal(power.File, copy.Power!.File);
            Assert.True(copy.ExpandWaves);
            Assert.Equal(logic.RangeEnd, copy.Logic.RangeEnd);
            Assert.Throws<ArgumentException>(() => project.Save(logic.File));
            Assert.Throws<InvalidDataException>(() => (project with { Version = 5 }).Save(path));
            Assert.Throws<InvalidDataException>(() => (project with { Power = null }).Save(path));
            Assert.Throws<InvalidDataException>(() => (project with { Logic = logic with { File = "wrong.exe" } }).Save(path));
            if (OperatingSystem.IsWindows())
                Assert.Throws<InvalidDataException>(() => (project with { Logic = logic with { File = @"\\server\share\data.dsl" } }).Save(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ChannelOrderMustMatchTheCaptureIncludingHiddenChannels()
    {
        var cap = new LogicCapture(Setup.Rate, Setup.Count,
            [new(0, "", true, []), new(2, "", true, []), new(5, "", true, [])], Setup.Decoders);
        Assert.Empty(Setup.Decode(cap, null, default).Frames);
        Assert.Empty((Setup with { ChannelOrder = [5, 0, 2] }).Decode(cap, null, default).Frames);
        foreach (int[] order in new int[][] { [5, 0], [5, 0, 5], [5, 0, 4] })
            Assert.Throws<InvalidDataException>(() => (Setup with { ChannelOrder = order }).Decode(cap, null, default));
        Assert.Throws<InvalidDataException>(() => (Setup with { Visible = [2, 2] }).Decode(cap, null, default));
    }

    [Fact]
    public void CheckCaptureAndProfileBeforeRestoring()
    {
        var capture = new LogicCapture(Setup.Rate, Setup.Count, [new(0, "", true, [])], Setup.Decoders);
        Assert.Empty(Setup.Decode(capture, null, default).Frames);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<LogicBus>("""{"Kind":0,"A":0}""");
        Assert.Equal(LogicEncoding.Auto, legacy!.TextEncoding);
        Assert.Throws<InvalidDataException>(() =>
            (Setup with { Decoders = [legacy with { TextEncoding = (LogicEncoding)42 }] }).Decode(capture, null, default));
        Assert.Throws<InvalidDataException>(() => Setup.Decode(capture with { Count = 500 }, null, default));
        Assert.Throws<InvalidDataException>(() => (Setup with { A = Setup.B }).Decode(capture, null, default));
        Assert.Throws<InvalidDataException>(() => (Setup with { SessionRule = true }).Decode(capture, null, default));
        Assert.Throws<InvalidDataException>(() => (Setup with { Tx = 0, Rx = 0 }).Decode(capture, null, default));
        Assert.Throws<ArgumentException>(() => (Setup with { Visible = [1] }).Decode(capture, null, default));
    }
}
