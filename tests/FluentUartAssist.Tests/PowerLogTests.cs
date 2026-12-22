using System.Buffers.Binary;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class PowerLogTests
{
    [Fact]
    public void MarkerPlacementReusesDeletedSlotAndMovesOnlyNearestMarker()
    {
        var first = new PowerMarkers().Place(700);
        Assert.Equal(new PowerMarkers(700, null), first);
        Assert.Equal(first, first.Place(700));
        var pair = first.Place(250);
        Assert.Equal(new PowerMarkers(700, 250), pair);
        Assert.Equal(new PowerMarkers(750, 250), pair.Place(750));
        Assert.Equal(new PowerMarkers(700, 300), pair.Place(300));
        Assert.Equal(new PowerMarkers(null, 250), pair.Remove(1));
        Assert.Equal(new PowerMarkers(50, 250), pair.Remove(1).Place(50));
        Assert.Equal(new PowerMarkers(700, 850), pair.Remove(2).Place(850));
        Assert.Equal(default, pair.Remove(2).Remove(1));
    }

    [Theory]
    [InlineData(60, 61)]
    [InlineData(297, 300)]
    [InlineData(150, 150)]
    [InlineData(208, 202)]
    [InlineData(100, 270)]
    public void PowerLabelsStaySeparatedAndOrderedAtEdgesAndCrossings(int a, int b)
    {
        double first = PowerMarkers.LabelLeft(a, b, true, 60, 300);
        double second = PowerMarkers.LabelLeft(b, a, false, 60, 300);
        Assert.InRange(first, 60, 300 - PowerMarkers.LabelWidth);
        Assert.InRange(second, 60, 300 - PowerMarkers.LabelWidth);
        Assert.True(Math.Abs(first - second) >= PowerMarkers.LabelWidth + 2);
        Assert.Equal(a <= b, first < second);
        Assert.Equal(136, PowerMarkers.LabelLeft(150, null, false, 60, 300));
    }

    private static string Slot(int id, bool volts = true, bool amps = true) => $"""
        <channel id="{id}">
          <sense_volt>{(volts ? 1 : 0)}</sense_volt><sense_curr>{(amps ? 1 : 0)}</sense_curr>
          <ident><model>Example</model><option><1ua>1</1ua><2ua>0</2ua></option></ident>
        </channel>
        """;

    private static MemoryStream Recording(string slots, float[] data, bool peaks = false, string dt = "0.01", int tail = 0)
    {
        using var stream = new MemoryStream();
        var header = $"""
            <!-- settings -->
            <dlog>
              {slots}
              <frame><tint>{dt}</tint><sense_minmax>{(peaks ? 1 : 0)}</sense_minmax>
              <date>"Wed Feb  4 12:34:56 2026"</date><time>50</time></frame>
            </dlog>
            """;
        stream.Write(Encoding.UTF8.GetBytes(header + "\r\n"));
        stream.Write([0, 2, 0, 23, 0, 42, 6, 10]);
        Span<byte> next = stackalloc byte[4];
        foreach (float n in data)
        {
            BinaryPrimitives.WriteSingleBigEndian(next, n);
            stream.Write(next);
        }
        stream.Write(new byte[tail]);
        return new(stream.ToArray());
    }

    [Fact]
    public void ParsesThreeColumnsPerSignalAndSignedPowerBounds()
    {
        using var stream = Recording(Slot(2), [3, 2, 4, -1, -2, 3, 4, 3, 5, 2, 1, 3], true);
        var log = PowerLog.Read(stream, default);
        Assert.Equal("2026-02-04 12:34:56", log.InstrumentDate);
        Assert.Equal(2, log.Count);
        Assert.Equal(.02, log.Duration);
        Assert.Equal(50, log.PlannedSeconds);
        Assert.Equal("Example", log.Traces[0].Model);
        Assert.Equal(new[] { "V", "A", "W" }, log.Traces.Select(t => t.Unit));
        Assert.Equal(-3, log.Traces[2][0]);
        var power = log.Measure(log.Traces[2], 1, 0);
        Assert.Equal(-8, power.Stats.PeakLow);
        Assert.Equal(15, power.Stats.PeakHigh);
        Assert.Equal(2.5, power.Stats.Mean);
        Assert.Equal(.05, power.Energy);
        Assert.Equal(.01, power.Delta);
        Assert.Equal(1, power.M1);
        Assert.Equal(0, power.M2);
    }

    [Fact]
    public void PerSlotPairingAndFixedSupplyNeverOverrideRecordedValues()
    {
        using var input = Recording(Slot(3, false) + Slot(1) + Slot(2, true, false), [2, 5, 4, 7]);
        var raw = PowerLog.Read(input, default);
        Assert.True(raw.NeedsVoltage);
        Assert.Equal(20, Assert.Single(raw.Traces.Where(t => t.Unit == "W").ToArray())[0]);
        var log = raw.WithVoltage(3.5);
        Assert.Equal(6, log.Traces.Length);
        Assert.Equal(7, log.Traces.Single(t => t.Unit == "W" && t.Slot == 3)[0]);
        Assert.Equal(7, log.Measure(log.Traces[0], 0, 0).Power!.Value.Mean);
        Assert.Equal(20, log.Measure(log.Traces[1], 0, 0).Power!.Value.Mean);
        Assert.Null(log.Measure(log.Traces[3], 0, 0).Power);
        Assert.Equal(5, log.WithVoltage(null).Traces.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => raw.WithVoltage(double.NaN));
    }

    [Fact]
    public void CursorStatisticsUseInclusiveBinsAndSkipOverrange()
    {
        using var input = Recording(Slot(1, false), [99, float.NaN, -3, 5, float.PositiveInfinity, 1.1e6f, 89], dt: "0.5", tail: 2);
        var log = PowerLog.Read(input, default);
        var t = log.Traces[0];
        var m = log.Measure(t, 5, 1);
        Assert.Equal(3, log.InvalidCount);
        Assert.Equal(2, log.TrailingBytes);
        Assert.Equal(2, m.Stats.Valid);
        Assert.Equal(5, m.Count);
        Assert.Equal(1, m.Stats.Mean);
        Assert.Equal(Math.Sqrt(17), m.Stats.Rms, 10);
        Assert.Equal(4, m.Stats.Deviation);
        Assert.Equal(-3, m.Stats.Min);
        Assert.Equal(5, m.Stats.Max);
        Assert.Equal(1, m.Integral);
        Assert.True(double.IsNaN(m.Stats.PeakHigh));
        Assert.Equal(0, log.Nearest(-10));
        Assert.Equal(6, log.Nearest(50));
        Assert.Equal(3, log.Nearest(1.3));
        Assert.True(double.IsNaN(log.Measure(t, 1, 1).Integral));
        Assert.Throws<ArgumentOutOfRangeException>(() => log.Measure(t, -1, 0));
    }

    [Fact]
    public void ReductionPreservesIsolatedSpikesAcrossBlocks()
    {
        var data = Enumerable.Range(0, 10017).Select(i => (float)(i % 5)).ToArray();
        data[7701] = 100;
        data[688] = -80;
        data[456] = float.NaN;
        using var input = Recording(Slot(1, false), data);
        var trace = PowerLog.Read(input, default).Traces[0];
        var stats = trace.Summarize(10, 9995);
        var numbers = data[10..9996].Where(float.IsFinite).Select(x => (double)x).ToArray();
        double mean = numbers.Average();
        Assert.Equal(numbers.Length, stats.Valid);
        Assert.Equal(mean, stats.Mean, 9);
        Assert.Equal(Math.Sqrt(numbers.Average(x => (x - mean) * (x - mean))), stats.Deviation, 9);
        Assert.Equal(numbers.Sum(), stats.Sum);
        var groups = trace.Buckets(10, 9995, 7).ToArray();
        Assert.Equal(7, groups.Length);
        Assert.Equal(numbers.Length, groups.Sum(s => s.Valid));
        Assert.Equal(7701, groups.MaxBy(s => s.Max).MaxAt);
        Assert.Equal(688, groups.MinBy(s => s.Min).MinAt);
    }

    [Fact]
    public void CsvIncludesAllSignalsEnvelopesAndPowerWithInvariantNumbers()
    {
        using var input = Recording(Slot(2), [2, 1, 3, 1, 0, 2, 3, 2, 4, 2, 1, 3], true);
        var log = PowerLog.Read(input, default);
        using var text = new StringWriter();
        log.Export(text, 1, 1);
        var lines = text.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(10, lines[0].Split(',').Length);
        Assert.Equal("0.01,3,2,4,2,1,3,6,2,12", lines[1]);
        Assert.Throws<OperationCanceledException>(() => log.Export(text, 0, 1, new(true)));
    }

    [Fact]
    public void RejectBadAndCancelledRecordings()
    {
        using var empty = Recording(Slot(1), [3]);
        using var invalid = Recording(Slot(1), [3, 5], dt: "NaN");
        using var duplicate = Recording(Slot(1) + Slot(1), [1, 2, 3, 4]);
        using var disabled = Recording(Slot(1, false, false), [1]);
        using var broken = new MemoryStream("no closing tag"u8.ToArray());
        foreach (var stream in new[] { empty, invalid, duplicate, disabled, broken })
            Assert.Throws<InvalidDataException>(() => PowerLog.Read(stream, default));
        using var normal = Recording(Slot(1), [3, 5]);
        Assert.Throws<OperationCanceledException>(() => PowerLog.Read(normal, new(true)));
    }
}
