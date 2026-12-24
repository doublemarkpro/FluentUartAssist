using System.IO.Compression;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LogicTests
{
    // All test captures are generated here, independent of device files.
    private static ZipArchive Archive(int count = 19, int version = 3, bool missing = false)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Part(string name, byte[] bytes)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(bytes);
            }
            Part("header", Encoding.UTF8.GetBytes($"""
                [version]
                version = {version}
                [header]
                device mode = 0
                total samples = {count}
                total probes = 1
                total blocks = 2
                samplerate = 2.5 MHz
                trigger pos = 16
                probe3 = Serial
                """));
            Part("decoders", """[{"id":"1:uart","channel":[{"rxtx":3}],"options":{"baudrate":9600}}]"""u8.ToArray());
            Part("L-3/0", [0xFE, 0xFF]);
            if (!missing) Part("L-3/1", [0xFA]);
        }
        ms.Position = 0;
        return new ZipArchive(ms);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void BlockBoundaryAndPartialByte(int version)
    {
        using var zip = Archive(version: version);
        var cap = LogicCapture.Read(zip, default);
        Assert.Equal(2500000, cap.Rate);
        Assert.Equal(16, cap.TriggerSample);
        Assert.Equal(9600, Assert.Single(cap.Buses).Baud);
        var ch = cap.Channel(3);
        Assert.Equal(new long[] { 1, 16, 17, 18 }, ch.Edges);
        Assert.False(ch.High(0));
        Assert.True(ch.High(15));
        Assert.False(ch.High(18));
    }

    [Fact]
    public void RejectInvalidAndCancelled()
    {
        using var bad = Archive(30);
        using var old = Archive(version: 1);
        using var missing = Archive(missing: true);
        Assert.Throws<InvalidDataException>(() => LogicCapture.Read(bad, default));
        Assert.Throws<InvalidDataException>(() => LogicCapture.Read(old, default));
        Assert.Throws<InvalidDataException>(() => LogicCapture.Read(missing, default));
        Assert.Throws<OperationCanceledException>(() => LogicCapture.Read(bad, new(true)));
    }

    private static LogicChannel Serial(int id, long start, byte[] bytes, bool inverted = false, bool bad = false)
    {
        List<long> edges = [];
        bool high = true;
        void Bit(bool level)
        {
            if (high != level) edges.Add(start);
            high = level;
            start += 10;
        }
        foreach (byte b in bytes)
        {
            Bit(false);
            for (int bit = 0; bit < 8; bit++) Bit((b & 1 << bit) != 0);
            Bit(!bad);
        }
        return new(id, "A", !inverted, [.. edges]);
    }

    private static LogicBus Uart(int pin) => new(LogicKind.Uart, pin, Baud: 1000);

    [Fact]
    public void PacketHeaderSelectionReassemblesAcrossUartLineBreakAndPreservesTiming()
    {
        byte[] data = [0xAA, 0x55, 1, 3, 4, 0x41, 0x0D, 0x0A, 0];
        byte[] packet = [.. data, .. Checksums.Calculate(data, Checksum.Modbus)];
        var cap = new LogicCapture(10000, 5000, [Serial(0, 200, [.. "OK\n"u8, .. packet, .. packet])], []);
        var plan = new LogicPlan([Uart(0)]);
        var regular = LogicDecoder.Decode(cap, plan, uartFraming: new());
        Assert.Equal([3, 11, 11], regular.Select(f => f.Symbols.Length));
        Assert.All(regular, f => Assert.Null(f.Protocol));
        var report = LogicPackets.Extract(cap, null, plan, new(), new(500, 700));
        var row = Assert.Single(report.Frames);
        Assert.Equal(packet, row.Bytes);
        Assert.Equal("正常", row.Status);
        Assert.Equal((500L, 1600L), (row.Start, row.End));
        var temp = report.LocateFields(row, WireDisplay.Default).Last();
        Assert.Equal((1000L, 1400L), (temp.Start, temp.End));
        Assert.Null(plan.Protocol);
        Assert.Empty(LogicPackets.Extract(cap, null, plan, new(), new(0, 500)).Frames);
        Assert.Equal(1600, Assert.Single(LogicPackets.Extract(cap, null, plan, new(), new(1620, 1770)).Frames).Start);
    }

    [Fact]
    public void EmbeddedLineBreakIsDataButRealTextLinesStillSplit()
    {
        var bytes = new byte[100];
        bytes[0] = 0xC4;
        bytes[88] = 13;
        bytes[89] = 10;
        var cap = new LogicCapture(10000, 12000, [Serial(1, 10, [.. "AT\r\nOK\n"u8, .. bytes])], []);
        var plan = new LogicPlan([Uart(1)]);
        var rows = LogicDecoder.Decode(cap, plan);
        Assert.Equal([4, 3, 100], rows.Select(r => r.Symbols.Length));
        Assert.Equal(bytes, rows[^1].Bytes);
        Assert.Equal("HEX", rows[^1].Uart!.Label);
        var rule = new FrameSpec { Header = [0xC4], FixedLength = 100, Check = "", Fields = [] };
        var packets = LogicPackets.Extract(cap, null, plan, rule, new(710, 810));
        var mixed = LogicPackets.Highlight(cap, new(cap, plan, rows), packets);
        Assert.Equal(3, mixed.Frames.Length);
        Assert.Equal(bytes, Assert.Single(mixed.Filter(0, cap.Count, -1, false, "type:协议")).Bytes);
        Assert.Equal("AT\\r\\n", mixed.Frames[0].Text);
    }

    [Fact]
    public void FramingProtectsPrintablePacketsAndSeparatesAdjacentText()
    {
        var plan = new LogicPlan([Uart(0)]);
        var spec = new FrameSpec { Header = "HD"u8.ToArray(), FixedLength = 6, Check = "", Fields = [] };
        var cap = new LogicCapture(10000, 5000, [Serial(0, 1, "ATHD\r\n12HD\r\n34OK\r\n"u8.ToArray())], []);
        var raw = LogicDecoder.Decode(cap, plan, uartFraming: spec);
        Assert.Equal([2, 6, 6, 4], raw.Select(f => f.Symbols.Length));
        Assert.Equal("OK\\r\\n", raw[^1].Text);
    }

    [Fact]
    public void HighlightRetainsSurroundingSymbolsOtherBusesAndOriginalReport()
    {
        var sample = FrameSpec.Sample();
        byte[] sent = [0, .. sample, .. sample, 0x7f, 0x33];
        var cap = new LogicCapture(10000, 6000, [Serial(0, 200, sent), Serial(1, 2700, "OK\r\n"u8.ToArray())], []);
        var plan = new LogicPlan([Uart(0), Uart(1)], Tx: 0, Rx: 1);
        var bus = new LogicReport(cap, plan, []).Decode();
        var spi = new LogicFrame("MOSI", 0, [new(330, 3300, 8)], "SPI");
        var original = new LogicReport(cap, plan, [bus.Frames[0], spi, bus.Frames[1]]);
        var packets = LogicPackets.Extract(cap, null, plan, new(), new(300, 1500), 0);
        var mixed = LogicPackets.Highlight(cap, original, packets);
        Assert.Equal([200L, 300L, 330L, 1400L, 2500L, 2700L], mixed.Frames.Select(f => f.Start));
        Assert.Equal(sent, mixed.Frames.Where(f => f.Channel == 0 && f.Bus == "UART").SelectMany(f => f.Bytes));
        Assert.Equal(2, mixed.Frames.Count(f => f.Protocol?.Valid == true));
        Assert.Equal(2, mixed.Filter(0, cap.Count, -1, false, "温度=25.5").Count());
        Assert.Equal("OK\\r\\n", mixed.Frames[^1].Text);
        Assert.Equal(0d, mixed.Frames[^1].ResponseMs);
        Assert.Equal(sent, original.Frames[0].Bytes);
        Assert.Null(original.Plan.Protocol);
        Assert.Throws<OperationCanceledException>(() => LogicPackets.Highlight(cap, original, packets, new(true)));
    }

    [Fact]
    public void SmartSelectionAlsoRecoversTextFromPendingAndProtocolOnlyDecoders()
    {
        var spec = new FrameSpec();
        var plan = new LogicPlan([Uart(0)], spec);
        var cap = new LogicCapture(10000, 5000, [Serial(0, 100, [.. "AT\n"u8, .. FrameSpec.Sample(), .. "OK\n"u8])], []);
        var pending = new LogicReport(cap, plan, []) { Pending = true };
        var decoded = pending.Decode();
        var full = new LogicViewport(0, cap.Count);
        var scope = new LogicViewport(400, 600);
        var packets = LogicPackets.Extract(cap, null, plan, spec, scope);
        foreach (var original in new[] { pending, decoded })
        {
            var context = LogicPackets.Context(cap, null, original, spec, full, full, scope, default);
            var result = LogicPackets.Highlight(cap, context, packets);
            Assert.Equal(["AT", "协议", "ASCII"], result.Frames.Select(f => f.Category));
        }
        Assert.Single(decoded.Frames);
        Assert.True(pending.Pending);
    }

    [Fact]
    public void HighlightCutsThroughSeveralRowsWithoutSwallowingTheNextStartBit()
    {
        var plan = new LogicPlan([Uart(0)]);
        var cap = new LogicCapture(10000, 6000, [Serial(0, 200, [.. "pre"u8, .. FrameSpec.Sample(), .. "post"u8])], []);
        var symbols = LogicDecoder.Decode(cap, plan).SelectMany(x => x.Symbols).ToArray();
        symbols[2] = symbols[2] with { End = symbols[3].Start + 2 };
        symbols[14] = symbols[14] with { Start = symbols[13].End - 2 };
        var context = new LogicReport(cap, plan, [new("UART", 0, symbols[..6], ""),
            new("UART", 0, symbols[6..9], ""), new("UART", 0, symbols[9..], "")]);
        var packets = LogicPackets.Extract(cap, null, plan, new(), new(500, 700));
        var result = LogicPackets.Highlight(cap, context, packets);
        Assert.Equal([3, 11, 4], result.Frames.Select(f => f.Symbols.Length));
        Assert.Equal(symbols, result.Frames.SelectMany(f => f.Symbols));
    }

    [Fact]
    public void PacketTimelineSeparatesChannelsAndLabelsCorruptAndPartialFrames()
    {
        var good = FrameSpec.Sample();
        byte[] bad = [.. good];
        bad[^1] ^= 1;
        var cap = new LogicCapture(10000, 6000, [
            Serial(1, 200, [.. bad, .. good, .. good[..6]]),
            Serial(2, 100, [.. good, 0xAA]), Serial(3, 1300, good[1..])], []);
        var plan = new LogicPlan([Uart(1), Uart(2), Uart(3)]);
        var result = LogicPackets.Extract(cap, null, plan, new(), new(0, cap.Count));
        Assert.Equal([100L, 200L, 1300L, 2400L], result.Frames.Select(f => f.Start));
        Assert.Equal(["正常", "校验失败", "正常", "帧不完整"], result.Frames.Select(f => f.Status));
        Assert.Equal(good[..6], result.Frames[^1].Bytes);
        Assert.Equal(2, Assert.Single(LogicPackets.Extract(cap, null, plan, new(), new(0, 300), 2).Frames).Channel);
        Assert.Throws<ArgumentException>(() => LogicPackets.Extract(cap, null, new([]), new(), new(0, 10)));
        Assert.Throws<OperationCanceledException>(() => LogicPackets.Extract(cap, null, plan, new(), new(0, 100), token: new(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PerFrameTextFlowsThroughMixedDecodingSearchAndCsv(bool mixed)
    {
        var plan = new LogicPlan([Uart(1)], mixed ? new FrameSpec() : null, Mixed: mixed);
        byte[] legacy = Charset.Gbk.EncodingFor(true).GetBytes("状态 正常\r\n");
        byte[] data = [.. legacy, .. "温度 21℃\r\n"u8, .. "AT\n"u8, 0x00, 0x81, 0xFF, 10];
        var cap = new LogicCapture(10000, 6000, [Serial(1, 0, data)], plan.Buses);
        var rows = LogicDecoder.Decode(cap, plan);
        var report = new LogicReport(cap, plan, rows);
        Assert.Equal(new[] { "GBK", "UTF-8", "ASCII", "HEX" }, rows.Select(r => r.Uart!.Label));
        if (mixed) Assert.Equal(new[] { "GBK", "UTF-8", "AT", "HEX" }, rows.Select(r => r.Category));
        Assert.Equal("状态 正常\\r\\n", LogicText.Render(rows[0], 50));
        Assert.Equal("温度 21℃\\r\\n", LogicText.Render(rows[1], 50));
        Assert.Equal("00 81 FF 0A", LogicText.Render(rows[3], 50));
        Assert.Equal(data, rows.SelectMany(r => r.Bytes).ToArray());
        Assert.Same(rows[0], Assert.Single(report.Filter(0, cap.Count, -1, false, "ch:D1 状态 type:GBK")));
        Assert.Same(rows[0], Assert.Single(report.Filter(0, cap.Count, -1, false, "ch:CH1 状态 type:GBK")));
        Assert.Same(rows[1], Assert.Single(report.Filter(0, cap.Count, -1, false, "type:UTF-8 温度")));
        var output = new StringWriter();
        report.WriteCsv(output, rows, WireDisplay.Default, default);
        Assert.Contains("状态 正常", output.ToString());
        Assert.Contains("温度 21℃", output.ToString());
        Assert.Contains(Packet.FormatHex(legacy), output.ToString());
        Assert.DoesNotContain("�", output.ToString());
    }

    [Theory]
    [InlineData("\r\n", @"\r\n", "CRLF")]
    [InlineData("\r", @"\r", "CR")]
    [InlineData("\n", @"\n", "LF")]
    [InlineData("", "", "")]
    public void PreserveLineBreaksInDetailsAndUsePlainEscapesInSingleLines(string ending, string escaped, string label)
    {
        var plan = new LogicPlan([Uart(1)], SplitLines: false);
        string raw = "测\tA\r\nB" + ending;
        var data = Encoding.UTF8.GetBytes(raw);
        var cap = new LogicCapture(10000, 6000, [Serial(1, 0, data)], plan.Buses);
        var f = Assert.Single(LogicDecoder.Decode(cap, plan));
        Assert.Equal(raw, f.Uart!.Raw);
        Assert.Equal(label, f.Uart.LineEnding);
        Assert.Equal(@"测\tA\r\nB" + escaped, f.Text);
        Assert.Equal(@"测\tA\r\n", f.Uart.Preview(7));
        Assert.Equal(data, f.Bytes);
        Assert.Equal(@"\r", LogicText.Symbol(13, LogicRadix.Ascii));
        Assert.Equal(@"\n", LogicText.Symbol(10, LogicRadix.Auto));
        var report = new LogicReport(cap, plan, [f]);
        Assert.Same(f, Assert.Single(report.Filter(0, cap.Count, -1, false, @"A\r\nB")));
        var output = new StringWriter();
        report.WriteCsv(output, [f], WireDisplay.Default, default);
        Assert.Equal(2, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains(@"测\tA\r\nB" + escaped, output.ToString());
    }

    [Fact]
    public void RawUartFramesDefaultToTextDetectionWithoutADecoderPlan()
    {
        LogicSymbol[] raw = [new(0, 1, 0xD6), new(1, 2, 0xD0)];
        Assert.Equal("GBK", LogicText.Classify(raw));
        Assert.Equal("中", LogicText.Render(new LogicFrame("UART", 0, raw, ""), 2));
        Assert.Equal("D6 D0", LogicText.Render(new LogicFrame("MISO", 0, raw, ""), 2));
        Assert.Equal("D6 D0", LogicText.Render(new LogicFrame("UART", 0, raw, "") { Format = LogicRadix.Hex }, 2));
    }

    [Fact]
    public void ForceOneChannelWithoutMovingOrReinterpretingPackets()
    {
        // C2 A1 is valid in both encodings, with different meanings.
        byte[] ambiguous = [0xC2, 0xA1, 10];
        var sample = FrameSpec.Sample();
        var plan = new LogicPlan([Uart(1), Uart(2)], new FrameSpec(), Mixed: true);
        var cap = new LogicCapture(10000, 6000,
            [Serial(1, 0, [.. ambiguous, .. sample]), Serial(2, 10, ambiguous)], plan.Buses);
        var original = new LogicReport(cap, plan, LogicDecoder.Decode(cap, plan));
        var report = original.WithEncoding(1, LogicEncoding.Gbk);
        Assert.Equal("¡\\n", original.Frames[0].Text);
        Assert.Equal("隆\\n", report.Frames[0].Text);
        Assert.Equal(LogicEncoding.Gbk, report.Plan.Buses[0].TextEncoding);
        Assert.Equal(LogicEncoding.Auto, report.Plan.Buses[1].TextEncoding);
        Assert.Same(original.Frames[0].Symbols, report.Frames[0].Symbols);
        Assert.Same(original.Frames[1], report.Frames[1]);
        Assert.Same(original.Frames[2], report.Frames[2]);
        Assert.Null(report.Frames[2].Uart);
        Assert.True(report.Frames[2].Protocol!.Valid);
        Assert.Equal("¡\\n", report.WithEncoding(1, LogicEncoding.Auto).Frames[0].Text);
        Assert.Throws<OperationCanceledException>(() => original.WithEncoding(1, LogicEncoding.Gbk, new(true)));
    }

    [Fact]
    public void PreviewAndWaveLabelsKeepWholeCharactersAndBytePositions()
    {
        static UartText Decode(byte[] bytes, LogicEncoding mode = LogicEncoding.Auto) =>
            UartText.Decode(bytes.Select(b => new LogicSymbol(0, 1, b)).ToArray(), mode);
        var text = Decode([0xEF, 0xBB, 0xBF, .. "测🌡\n"u8]);
        Assert.Equal("测🌡\\n", text.Text);
        Assert.Equal(new[] { (3, 3), (6, 4), (10, 1) }, text.Characters().Select(c => (c.Offset, c.Length)));
        Assert.Equal("", text.Preview(5));
        Assert.Equal("测", text.Preview(9));
        Assert.Equal("测🌡", text.Preview(10));
        var gbk = Charset.Gbk.EncodingFor(true).GetBytes("A调试");
        Assert.Equal("A调", Decode(gbk).Preview(4));
        Assert.Equal(new[] { (0, 1), (1, 2), (3, 2) }, Decode(gbk).Characters().Select(c => (c.Offset, c.Length)));
        Assert.False(Decode(gbk, LogicEncoding.Utf8).Readable);
        Assert.False(Decode([0x81]).Readable);
        Assert.False(Decode([65, 0, 66]).Readable);
        Assert.False(UartText.Decode([new(0, 10, 65, "error")], LogicEncoding.Auto).Readable);
    }

    [Fact]
    public void WheelZoomKeepsPointerAndCursorsSnapOnlyToVisibleEdges()
    {
        var view = new LogicViewport(0, 1200);
        var zoom = view.Zoom(1200, .25, 120);
        Assert.Equal(new LogicViewport(100, 900), zoom);
        Assert.Equal(view, zoom.Zoom(1200, .25, -120));
        Assert.Equal(16, LogicViewport.Fit(1200, 1180, 3).Width);
        Assert.Equal(new LogicViewport(0, 8), LogicViewport.Fit(8, -50, 12));
        LogicChannel ch = new(0, "", true, [99, 140, 160, 902]);
        Assert.Equal(140, zoom.Snap(145, 6, [ch]));
        Assert.Equal(153, zoom.Snap(153, 6, [ch]));
        Assert.Equal(100, zoom.Snap(100, 5, [ch]));
        Assert.Equal(900, zoom.Snap(900, 5, [ch]));
    }

    [Fact]
    public void MixedSerialRetainsLinesAndBinaryAndUsesPerDecoderOptions()
    {
        byte[] payload = [0xC4, 0x36, 13, 10, 1];
        byte[] packet = [.. payload, .. Checksums.Calculate(payload, Checksum.Modbus)];
        byte[] bytes = [.. "AT+ID\r\n"u8, .. packet, .. packet, .. "OK\r\n"u8, 0xFF];
        FrameSpec spec = new() { Header = [0xC4, 0x36], FixedLength = packet.Length,
            Fields = [new() { Name = "计数", ByteOffset = 2, Type = ValueTypeCode.UInt8 }] };
        var plan = new LogicPlan([Uart(1), Uart(2) with { UseProtocol = false, Format = LogicRadix.Binary }], spec, Mixed: true);
        var cap = new LogicCapture(10000, 5000, [Serial(1, 10, bytes), Serial(2, 20, packet)], []);
        var frames = LogicDecoder.Decode(cap, plan);
        var rows = frames.Where(f => f.Channel == 1).ToArray();
        Assert.Equal(bytes, rows.SelectMany(f => f.Bytes).ToArray());
        Assert.Equal(new[] { "AT", "协议", "协议", "ASCII", "HEX" }, rows.Select(f => f.Category));
        Assert.Equal("AT+ID\\r\\n", LogicText.Render(rows[0], 20));
        Assert.Equal("FF", LogicText.Render(rows[^1], 4));
        Assert.StartsWith("11000100", LogicText.Render(frames.First(f => f.Channel == 2), 1));
        Assert.All(frames.Where(f => f.Channel == 2), f => Assert.Null(f.Protocol));
        var report = new LogicReport(cap, plan, frames);
        Assert.Equal(2, report.Filter(0, cap.Count, -1, false, "ch:D1 type:协议 计数=13 C4 36").Count());
        Assert.Empty(report.Filter(0, cap.Count, -1, false, "C4 0D"));
        Assert.Empty(report.Filter(0, cap.Count, -1, false, "43 60"));
        Assert.Single(report.Filter(0, cap.Count, -1, false, "type:at ID"));
        Assert.Throws<OperationCanceledException>(() => report.Filter(0, cap.Count, -1, false, "", new(true)).ToArray());
    }

    [Fact]
    public void MixedRejectsCorruptionAndFindsEmbeddedFramesWithoutDoubleCounting()
    {
        var spec = new FrameSpec { Header = [0xCF], LengthOffset = 1, Adjustment = 4, Fields = [] };
        byte[] good = [0xCF, 1, 2];
        byte[] bytes = [0xCF, 6, 1, 0xCF, 70, .. good, .. Checksums.Calculate(good, Checksum.Modbus), .. "AT\n"u8, 0xCF];
        var plan = new LogicPlan([Uart(0)], spec, Mixed: true);
        var cap = new LogicCapture(10000, 5000, [Serial(0, 10, bytes)], []);
        var rows = LogicDecoder.Decode(cap, plan);
        Assert.Equal(bytes, rows.SelectMany(f => f.Bytes).ToArray());
        Assert.Equal(510, Assert.Single(rows, f => f.Protocol?.Valid == true).Start);
        Assert.Contains(rows, f => f.Status == "校验失败");
        Assert.Contains(rows, f => f.Category == "AT");
        Assert.Equal("帧不完整", rows[^1].Status);
    }

    [Theory]
    [InlineData(LogicRadix.Decimal, "65")]
    [InlineData(LogicRadix.Ascii, "A")]
    [InlineData(LogicRadix.Binary, "01000001")]
    [InlineData(LogicRadix.Octal, "101")]
    [InlineData(LogicRadix.Hex, "41")]
    public void DisplayFormats(LogicRadix format, string expected) =>
        Assert.Equal(expected, LogicText.Symbol(65, format));

    [Fact]
    public void RejectShortIdleWithoutAlteringOriginalEdges()
    {
        var noise = new LogicChannel(1, "", false, [30, 31, 200]);
        var cap = new LogicCapture(10000, 300, [noise], []);
        Assert.Empty(LogicDecoder.Decode(cap, new([Uart(1)])));
        Assert.Equal("停止位错误", Assert.Single(LogicDecoder.Decode(cap, new([Uart(1) with { RejectGlitches = false }]))).Error);
        Assert.Equal(new long[] { 30, 31, 200 }, noise.Edges);
    }

    [Fact]
    public void IsolationOfAdjacentSerialStreams()
    {
        var plan = new LogicPlan([Uart(0), Uart(1)], new() { Header = [0xA1], FixedLength = 3, Check = "", Fields = [] });
        var cap = new LogicCapture(10000, 1000, [Serial(0, 10, [0xA1, 0x5C]), Serial(1, 50, [0x55, 0xA1, 0x22, 0x33])], plan.Buses);
        var only = Assert.Single(LogicDecoder.Decode(cap, plan));
        Assert.Equal(150, only.Start);
        Assert.Equal(1, only.Channel);
    }

    [Fact]
    public void SelectCompleteFramesMeasureLatencyAndFilter()
    {
        var plan = new LogicPlan([Uart(1), Uart(0) with { Invert = true }], Tx: 1, Rx: 0, TimeoutMs: 4);
        var cap = new LogicCapture(10000, 2000, [Serial(1, 10, "Q\n"u8.ToArray()), Serial(0, 260, "A\n"u8.ToArray(), true)], plan.Buses);
        var rows = LogicDecoder.Decode(cap, plan);
        var report = new LogicReport(cap, plan, rows);
        Assert.Equal(2, rows.Length);
        Assert.Equal(5d, rows[1].ResponseMs);
        Assert.True(rows[0].TimedOut);
        Assert.Same(rows[0], Assert.Single(report.Filter(10, 210, -1, true, "51 0a")));
        Assert.Empty(report.Filter(11, 459, -1, false, ""));
        Assert.Equal("A\\n", Assert.Single(report.Filter(260, 460, 0, false, "A")).Text);
        Assert.Throws<OperationCanceledException>(() => LogicDecoder.Decode(cap, plan, new(true)));
    }

    [Fact]
    public void EscapedProtocolUsesOriginalPositionsAndPerChannelState()
    {
        FrameSpec spec = new() { Header = [0xAB], FixedLength = 3, Check = "", Escaped = true,
            Fields = [new() { Name = "采样", ByteOffset = 1, Order = "BA" }] };
        var plan = new LogicPlan([Uart(0), Uart(1)], spec);
        var cap = new LogicCapture(10000, 1500, [Serial(0, 50, [3, 0xAB, 0x7D, 0x5D, 1, 0xAB, 0, 0]), Serial(1, 70, [0, 5])], plan.Buses);
        var frames = LogicDecoder.Decode(cap, plan);
        Assert.Equal(2, frames.Length);
        Assert.Equal(150, frames[0].Start);
        Assert.Equal(550, frames[0].End);
        Assert.Equal(550, frames[1].Start);
        var report = new LogicReport(cap, plan, frames);
        Assert.Equal("0x017D", Assert.Single(report.Fields(frames[0], WireDisplay.Hex)).Text);
        var location = Assert.Single(report.LocateFields(frames[0], WireDisplay.Hex));
        Assert.Equal(250, location.Start);
        Assert.Equal(550, location.End);
        Assert.Equal(2, report.Filter(0, 1500, 0, false, "采样").Count());
    }

    [Fact]
    public void ReportSupportsNumericOverrideShortFramesAndSafeCsv()
    {
        var plan = new LogicPlan([Uart(0)]);
        var cap = new LogicCapture(10000, 1500, [Serial(0, 50, [61, 49, 10, 0x3F, 0x80, 0, 0])], plan.Buses);
        var rows = LogicDecoder.Decode(cap, plan);
        var report = new LogicReport(cap, plan, rows, new() { Type = ValueTypeCode.UInt32 });
        Assert.Equal("长度不足", Assert.Single(report.Fields(rows[0], WireDisplay.Float)).Status);
        Assert.Equal("1", Assert.Single(report.Fields(rows[1], WireDisplay.Float)).Text);
        var output = new StringWriter();
        report.WriteCsv(output, rows, WireDisplay.Hex, default);
        Assert.Contains("'=1", output.ToString());
        Assert.Contains("0x3F800000", output.ToString());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void SpiEdgesBothLinesAndChipSelect(int mode, bool reverse)
    {
        var clk = new LogicChannel(0, "", mode >= 2, [.. Enumerable.Range(1, 48).Select(n => n * 10L)]);
        var cs = new LogicChannel(1, "", true, [165, 325]);
        LogicChannel Data(int pin, byte value)
        {
            List<long> edges = [];
            bool last = false;
            for (int i = 0; i < 8; i++)
            {
                bool next = (value & 1 << (reverse ? i : 7-i)) != 0;
                long time = 170 + mode % 2 * 10 + i * 20;
                if (next != last) edges.Add(time - 3);
                edges.Add(time + 3);
                last = !next;
            }
            return new(pin, "", false, [.. edges]);
        }
        var cap = new LogicCapture(10000, 500, [clk, cs, Data(2, 0x72), Data(3, 0xBC)], []);
        var frames = LogicDecoder.Decode(cap, new([new(LogicKind.Spi, 0, 2, 3, 1, Mode: mode, Reverse: reverse)]));
        Assert.Equal(2, frames.Length);
        Assert.Equal(0x72, frames[0].Bytes[0]);
        Assert.Equal(0xBC, frames[1].Bytes[0]);
    }

    [Fact]
    public void I2cAddressWriteAckAndStop()
    {
        List<long> clocks = [], values = [5];
        bool last = false;
        int time = 10;
        foreach (int value in new[] { 0x54, 0xF1 })
        {
            for (int bit = 7; bit >= -1; bit--)
            {
                clocks.Add(time);
                bool level = bit != -1 && (value & 1 << bit) != 0;
                if (last != level) values.Add(time + 2);
                last = level;
                clocks.Add(time + 6);
                time += 10;
            }
        }
        values.Add(time);
        var cap = new LogicCapture(10000, 500, [new(0, "", true, [.. clocks]), new(1, "", true, [.. values])], []);
        var row = Assert.Single(LogicDecoder.Decode(cap, new([new(LogicKind.I2c, 0, 1)])));
        Assert.Equal(new byte[] { 0x54, 0xF1 }, row.Bytes);
        Assert.Contains("0x2A", row.Meaning);
        Assert.Equal("正常", row.Status);
    }

    [Fact]
    public void RtuCrcAndUartErrors()
    {
        byte[] prefix = [2, 3, 0, 0, 0, 1];
        var valid = Serial(0, 100, [.. prefix, .. Checksums.Calculate(prefix, Checksum.Modbus)]);
        var invalid = Serial(1, 120, [.. prefix, 0, 0]);
        var cap = new LogicCapture(10000, 2000, [valid, invalid, Serial(2, 400, [0x42], bad:true)], []);
        var frames = LogicDecoder.Decode(cap, new([new(LogicKind.Modbus, 0, Baud: 1000), new(LogicKind.Modbus, 1, Baud: 1000), Uart(2)]));
        Assert.Equal("正常", frames[0].Status);
        Assert.Contains("数量 1", frames[0].Meaning);
        Assert.Equal("CRC 错误", frames[1].Status);
        Assert.Equal("停止位错误", frames[2].Status);
    }
}
