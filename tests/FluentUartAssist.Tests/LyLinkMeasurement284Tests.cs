using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkMeasurement284Tests
{
    [Fact]
    public void AllSixteenChannelsParticipateInTriggerAndExport()
    {
        var scope = new LyLinkScope(new(LyLinkScopeEdge.Rising, 15, .5, 4));
        byte[] Row(int last) => Encoding.ASCII.GetBytes(string.Join(",", Enumerable.Range(1, 15)) + $",{last}\n");
        scope.Push(Row(0), 0);
        scope.Push("wrong,columns\n"u8, .1);
        Assert.Contains("应有 16 列", scope.LastRejected);
        scope.Push(Row(1), .2);
        Assert.Null(scope.TriggerIndex);
        scope.Push(Row(0), .3);
        scope.Push(Row(1), .4);
        scope.Push(Row(2), .5);
        Assert.Equal(16, scope.Names.Count);
        Assert.Equal(3, scope.TriggerIndex);
        Assert.True(scope.Complete);
        Assert.Contains("CH15,CH16", LyLinkScope.Csv(scope.Names, scope.Window(8), scope.TriggerIndex));
    }

    [Fact]
    public void SettingsOnlyApplyToMatchingSchemaAndLegalRanges()
    {
        var profile = new LyLinkScopeProfile(["C1", "C2"], [new("A", -1, 2), new()], 3, true);
        var loaded = JsonSerializer.Deserialize<LyLinkScopeProfile>(JsonSerializer.Serialize(profile))!;
        loaded.Validate(profile.Channels);
        Assert.Equal((-1d, 2d), loaded.Scales[0].Resolve(new(-3, 3, 0, 0)));
        Assert.Throws<InvalidDataException>(() => loaded.Validate(["C2", "C1"]));
        Assert.Throws<InvalidDataException>(() => (loaded with { Visible = 0 }).Validate(profile.Channels));
        Assert.False(new LyLinkScopeScale("A", 0, 0).IsValid);
        Assert.False(new LyLinkScopeScale("A", null, 1).IsValid);
    }

    [Fact]
    public void FiveMinuteHistoryStaysBoundedAfterWrapAndWhilePaused()
    {
        var history = new LyLinkHistory(300);
        for (int i = 0; i < 340; i++)
            history.Append(Enumerable.Range(0, 1000).Select(j => new LyLinkSample(i + j * .001, 3.3, 5)).ToArray());
        history.Pause(true);
        var start = history.Points[0].Seconds;
        Assert.InRange(start, 39.998, 40.001);
        Assert.InRange(history.Points.Count, 300000, 300001);
        history.Append([new(1000, 3, 1)]);
        Assert.Equal(start, history.Points[0].Seconds);
        history.Pause(false);
        Assert.Single(history.Points);
        var demo = LyLinkPowerAnalysis.Measure(LyLinkPowerAnalysis.Demo(300), 0)!;
        Assert.Equal(300, demo.Duration);
        Assert.Equal(298.48, demo.CoveredSeconds, 6);
    }

    [Theory]
    [InlineData(-999)]
    [InlineData(-.0001)]
    [InlineData(0)]
    [InlineData(.01)]
    [InlineData(999)]
    public void CurrentScalePreservesPolarityAndZero(double current)
    {
        double scaled = LyLinkPowerAnalysis.SymLog(current);
        Assert.Equal(Math.Sign(current), Math.Sign(scaled));
        Assert.Equal(current, LyLinkPowerAnalysis.Unscale(scaled), 9);
    }

    [Fact]
    public void BatteryEstimateUsesNetCurrentAndOnlyRecordedTime()
    {
        LyLinkSample[] data = [new(0, 3, 6), new(1, 3, 4), new(100, 3, 5, true), new(102, 3, 5)];
        var stats = LyLinkPowerAnalysis.Measure(data, 2)!;
        Assert.Equal(200d, LyLinkPowerAnalysis.Hours(stats, 1000));
        Assert.Null(LyLinkPowerAnalysis.Hours(stats with { ChargeMillicoulombs = -2 }, 1000));
        Assert.Null(LyLinkPowerAnalysis.Hours(stats with { CoveredSeconds = 0 }, 1000));
    }

    [Fact]
    public void PulseSearchIgnoresBoundaryFragmentsAndFindsRisingThenFalling()
    {
        var wave = LyLinkLogic.Unpack([0x21, 0x20, 0x31, 0x20, 0x11], 1, 10, 1_000_000, null);
        var pulse = new LyLinkLogicPattern(LyLinkPatternKind.Pulse, 0, true, 2, 3);
        Assert.Equal((4L, 7L), pulse.Find(wave));
        Assert.Null(pulse.Find(wave, 5));
        Assert.Null((pulse with { MaxUs = 2 }).Find(wave));
        Assert.Equal((4L, 7L), (pulse with { Kind = LyLinkPatternKind.Sequence, NextHigh = false }).Find(wave));
        Assert.Equal((2L, 4L), (pulse with { High = false }).Find(wave));
    }

    [Fact]
    public void HardwarePatternUsesSampleUnitsAndSeparateFirstAndSecondEdges()
    {
        var pattern = new LyLinkLogicPattern(LyLinkPatternKind.Pulse, 3, true, 2.5, 12);
        var settings = new LyLinkLogicSettings(2_000_000, 786432) { ExtendedDepth = true, Pattern = pattern };
        var p = settings.Command();
        Assert.Equal(32, p.Length);
        Assert.Equal(786432, BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(6)));
        Assert.Equal(3, p[16]);
        Assert.Equal(new byte[] { 1, 3, 1, 5, 0, 0, 0, 24, 0, 0, 0 }, p[21..]);
        var seq = pattern with { Kind = LyLinkPatternKind.Sequence, NextChannel = 2, NextHigh = false };
        var s = (settings with { Pattern = seq }).Command();
        Assert.Equal(1, s[13]);
        Assert.Equal(2, s[21]);
        Assert.Equal(24, s[24]);
        Assert.Equal(2, s[30]);
        Assert.Throws<ArgumentException>(() => (settings with { ExtendedDepth = false }).Command());
        Assert.Throws<ArgumentException>(() => (settings with { Dio = LyLinkLogicTrigger.Either }).Command());
    }

    [Fact]
    public void StreamDropsOldestPartialRunAndStartsFreshAfterOverflow()
    {
        var stream = new LyLinkLogicStream(20000, 8);
        stream.Push([0x51, 0x20, 0x33], 0);
        var capture = stream.Snapshot(0);
        Assert.Equal(10, capture.Received);
        Assert.Equal(8, capture.Wave.Count);
        Assert.Equal(new[] { 3L, 5L }, capture.Wave.Channel(0).Edges);
        stream.Push([0x22], 1);
        var next = stream.Snapshot(100);
        Assert.Equal(1u, next.OverflowCount);
        Assert.Equal(2, next.Wave.Count);
        Assert.Empty(next.Wave.Channel(0).Edges);
        Assert.True(next.Wave.Channel(1).Initial);
    }

    [Fact]
    public void VariableLengthRunsCanSpanPacketsButNeverBridgeMissingBytes()
    {
        var stream = new LyLinkLogicStream(1_000_000, 768 * 1024);
        stream.Push([0x0F, 0x80, 0x80], 0);
        Assert.True(stream.Partial);
        stream.Push([0x30], 0);
        Assert.Equal(786432, stream.Snapshot(0).Wave.Count);
        stream.Push([0x00], 0);
        Assert.Throws<InvalidDataException>(() => stream.Push([0x20], 1));
        var corrupt = new LyLinkLogicStream(1_000_000, 1);
        Assert.Throws<InvalidDataException>(() => corrupt.Push([1, 0x80, 0x80, 0x80, 0x80, 0x10], 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StreamingReadsBoundedFramesAndRestoresOnFailureOrCompletion(bool fail)
    {
        List<byte[]> sent = [];
        var client = new LyLinkClient(bytes =>
        {
            sent.Add(bytes);
            return bytes[1] switch
            {
                0x54 => [128, 0, 0, 9, 0x40, 0x42, 0x0F, 0],
                0x55 => [128, 0, 5, 0, 0, 3, fail ? (byte)4 : (byte)2, 0, 0, 0, 0, 0, 0x21, 0x70],
                0x52 => [128, 0, 0],
                _ => throw new Exception()
            };
        });
        if (fail) Assert.Throws<InvalidDataException>(() => client.StreamLogic(2_000_000, 256, null, default));
        else
        {
            var result = client.StreamLogic(2_000_000, 256, null, default)!;
            Assert.Equal(9, result.Wave.Count);
            Assert.Equal(1_000_000, result.Wave.Rate);
        }
        Assert.Equal(new byte[] { 128, 0x54, 128, 132, 30, 0, 0, 0 }, sent[0]);
        Assert.Equal(new byte[] { 128, 0x55, 240, 1, 1 }, sent[1]);
        Assert.Equal(new byte[] { 128, 0x52, 1 }, sent[^1]);
    }

    [Fact]
    public void MixedBusFramesKeepByteLocationsInJsonAndModbusHasValidCrc()
    {
        var wave = LyLinkLogic.Example(LogicKind.Uart);
        var plan = LyLinkLogic.Combine([.. LyLinkLogic.DefaultPlan(LogicKind.Uart).Buses, new(LogicKind.I2c, 1, 0)]);
        var report = new LogicReport(wave, plan, []).Decode();
        var sensor = Assert.Single(report.Filter(0, wave.Count, -1, false, "type:I²C"));
        Assert.Contains("0x48", LyLinkLogic.I2cHint(sensor));
        Assert.Contains(report.Frames, f => f.Bus == "UART");
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            LyLinkLogic.Save(file, LyLinkLogicExport.Json, wave, report, [sensor]);
            using var parsed = JsonDocument.Parse(File.ReadAllBytes(file));
            var row = parsed.RootElement.GetProperty("frames")[0];
            Assert.Equal("900119", row.GetProperty("hex").GetString());
            Assert.Equal(sensor.Start, row.GetProperty("symbols")[0].GetProperty("start").GetInt64());
        }
        finally { File.Delete(file); }
        var rtu = LogicDecoder.Decode(LyLinkLogic.Example(LogicKind.Modbus), LyLinkLogic.DefaultPlan(LogicKind.Modbus));
        Assert.Equal(2, rtu.Length);
        Assert.All(rtu, r => Assert.Equal("正常", r.Status));
    }
}
