using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicUartProbeTests
{
    private static LogicCapture Make(int baud, int bits, int parity, bool invert, int stops, long rate,
        byte[]? payload = null)
    {
        var edges = new List<long>();
        bool level = true;
        int pos = 5;
        void Emit(bool bit)
        {
            if (bit != level) edges.Add((long)Math.Round(rate * (double)pos / baud));
            level = bit;
            pos++;
        }
        foreach (byte value in payload ?? "FluentBench 3.3V UART: Ready.\r\n0123456789"u8.ToArray())
        {
            Emit(false);
            bool odd = false;
            for (int i = 0; i < bits; i++)
            {
                bool bit = (value & (1 << i)) != 0;
                odd ^= bit;
                Emit(bit);
            }
            if (parity != 0) Emit(odd ^ (parity == 2));
            for (int s = 0; s < stops; s++) Emit(true);
        }
        return new(rate, (long)((pos + 4d) * rate / baud), [new(5, "TX", !invert, [.. edges])], []);
    }

    [Theory]
    [InlineData(460800, 8, 0, false, 1, 1000000)]
    [InlineData(115200, 8, 0, false, 1, 1000000)]
    [InlineData(9600, 7, 1, false, 1, 1000000)]
    [InlineData(57600, 8, 2, true, 1, 2400000)]
    [InlineData(19200, 8, 0, false, 2, 1000000)]
    [InlineData(250000, 8, 0, false, 1, 1000000)]
    [InlineData(100000, 8, 1, true, 2, 2000000)]
    [InlineData(115200, 8, 0, false, 1, 1152000)]
    public void RanksMatchingParameters(int baud, int bits, int parity, bool invert, int stops, long rate)
    {
        var cap = Make(baud, bits, parity, invert, stops, rate);
        var results = LogicUartProbe.Suggest(cap, 5);
        Assert.NotEmpty(results);
        var best = results[0];
        Assert.Equal((baud, bits, parity, invert, stops), (best.Bus.Baud, best.Bus.Bits, best.Bus.Parity, best.Bus.Invert, best.Bus.Stops));
        Assert.Equal(0, best.Errors);
        Assert.True(results.Length <= 3);
    }

    [Theory]
    [InlineData(460800, 8, 0, false, 1)]
    [InlineData(500000, 8, 2, true, 2)]
    [InlineData(333333, 7, 1, false, 1)]
    [InlineData(250001, 8, 0, true, 1)]
    public void TrialModeSamplesAtBitCentersEvenAcrossAdjacentBytes(int baud, int bits, int parity, bool invert, int stops)
    {
        var payload = Enumerable.Range(0, 256).Select(i => (byte)(i & ((1 << bits) - 1))).ToArray();
        var cap = Make(baud, bits, parity, invert, stops, 1_000_000, payload);
        var bus = new LogicBus(LogicKind.Uart, 5, Baud: baud, Invert: invert, Bits: bits, Parity: parity, Stops: stops);
        var report = new LogicReport(cap, new([bus]), []).Decode();
        Assert.Null(report.Failure);
        Assert.Contains("CH5 低采样试解", report.TrialNotice);
        var data = report.Frames.SelectMany(f => f.Symbols).ToArray();
        Assert.Equal(payload, data.Select(b => b.Value));
        Assert.All(data, symbol => Assert.Null(symbol.Error));
        Assert.All(data.Zip(data.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start));
        Assert.Equal(bus, Assert.Single(DecoderSettings.From(report, null).Compatible(cap)));
        Assert.Equal(bus, Assert.Single(LogicReport.Prepare(cap, report).Plan.Buses));
        Assert.Empty(DecoderSettings.From(report, null).Compatible(cap with { Rate = 2 * baud - 1 }));
    }

    [Fact]
    public void OneTrialChannelPreservesExistingDecodersAndWarnsOnlyOnAffectedChannel()
    {
        var data = Make(460800, 8, 0, false, 1, 1_000_000);
        var slow = Make(115200, 8, 0, false, 1, 1_000_000);
        var cap = slow with { Channels = [slow.Channels[0] with { Id = 0 }, slow.Channels[0] with { Id = 1 },
            data.Channels[0] with { Id = 3 }] };
        LogicBus[] buses = [new(LogicKind.Uart, 0), new(LogicKind.Uart, 1), new(LogicKind.Uart, 3, Baud: 460800)];
        var report = new LogicReport(cap, new(buses), []).Decode();
        Assert.Null(report.Failure);
        Assert.Equal([0, 1, 3], report.Frames.Select(f => f.Channel).Distinct().Order());
        Assert.StartsWith("CH3 低采样试解", report.TrialNotice);
        using var csv = new StringWriter();
        report.WriteCsv(csv, report.Frames, WireDisplay.Hex, default);
        var lines = csv.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(report.Frames.Length + 1, lines.Length);
        Assert.All(report.Frames.Zip(lines.Skip(1)), pair =>
            Assert.Equal(pair.First.Channel == 3, pair.Second.Contains("低采样试解")));
        Assert.Equal("", report.WithoutDecoder(2).TrialNotice);
        Assert.Contains("2 MHz", LogicSerialRate.Guidance(cap.Rate, 460800, 3));
        Assert.Null(LogicSerialRate.Guidance(cap.Rate, 250000, 3));
        Assert.Contains("无法解码", LogicSerialRate.Guidance(cap.Rate, 500001, 3));
        Assert.False(LogicSerialRate.CanDecode(cap.Rate, int.MaxValue));
        Assert.False(LogicSerialRate.CanDecode(cap.Rate, 0));
    }

    [Fact]
    public void InconclusiveCapturesAreNotGuessed()
    {
        var cap = Make(115200, 8, 0, false, 1, 1000000, [1]);
        Assert.Empty(LogicUartProbe.Suggest(cap, 5));
        Assert.Empty(LogicUartProbe.Suggest(cap with { Channels = [new(5, "", true, [])] }, 5));
        var pwm = Enumerable.Range(0, 120).Select(n => n * 100L + (n % 2 == 0 ? 10 : 40)).ToArray();
        Assert.Empty(LogicUartProbe.Suggest(cap with { Count = 13000, Channels = [new(5, "", false, pwm)] }, 5));
        Assert.Throws<OperationCanceledException>(() => LogicUartProbe.Suggest(cap, 5, token: new(true)));
    }

    [Fact]
    public void DiagnosticsSeparateFrameStatusFromByteErrorsAndNacks()
    {
        LogicFrame[] rows = [
            new("UART", 3, [new(0, 1, 42)], ""),
            new("UART", 3, [new(1, 2, 43, "奇偶校验错误")], "", "奇偶校验错误"),
            new("I²C", 4, [new(1, 2, 1, Nack: true)], "")
        ];
        var summary = LogicQuality.Summarize(rows);
        Assert.Equal(50, summary[0].PassRate);
        Assert.Equal(1, summary[0].BadSymbols);
        Assert.Equal("奇偶校验错误", summary[0].Issues.Single().Key);
        Assert.Equal(1, summary[1].Nacks);
        Assert.Equal(100, summary[1].PassRate);
        Assert.Empty(LogicQuality.Summarize([]));
    }

    [Fact]
    public void LongBinaryStreamUsesBoundedTrialsAndKeepsOriginalData()
    {
        var random = new Random(11);
        var bytes = new byte[2000];
        random.NextBytes(bytes);
        var cap = Make(921600, 8, 0, false, 1, 10000000, bytes);
        var best = LogicUartProbe.Suggest(cap, 5)[0];
        Assert.Equal(921600, best.Bus.Baud);
        Assert.InRange(best.Symbols, 4, 160);
        Assert.Equal(bytes, LogicDecoder.Decode(cap, new([best.Bus])).SelectMany(f => f.Bytes).ToArray());
    }
}
