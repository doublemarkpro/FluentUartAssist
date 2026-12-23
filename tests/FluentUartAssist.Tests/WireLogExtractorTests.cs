using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class WireLogExtractorTests
{
    private static readonly string Sample = Packet.FormatHex(FrameSpec.Sample());

    private static (WireExtraction, List<WireFrame>) Read(string text, FrameSpec? spec = null)
    {
        var frames = new List<WireFrame>();
        var stats = WireLogExtractor.Extract(spec ?? new(), text, DateTime.UnixEpoch, frames.Add);
        return (stats, frames);
    }

    [Fact]
    public void MixedLogUsesSourceLinesAndIgnoresNumbersInsideDebugOutput()
    {
        var log = "[DEBUG] Boot OK, v1.0\r\n2026-12-23 09:12:33.001   ↙ RX   aa  55  01 03 04\r\n" +
            "[DEBUG] adc=2048 value=12.42\r[09:12:33.013] RX: " + Sample[15..] + "\n\n" +
            "[INFO] read complete. TX: 00 " + Sample.Replace(" ", "") + " FF 发送完成";
        var (stats, frames) = Read(log);
        Assert.Equal(2, stats.Valid);
        Assert.Equal(log.Count(c => !char.IsWhiteSpace(c)) - 4 * FrameSpec.Sample().Length, stats.IgnoredCharacters);
        Assert.Equal([(2, 4), (6, 6)], frames.Select(f => (f.FirstLine, f.LastLine)));
        Assert.All(frames, frame =>
        {
            Assert.Equal(FrameSpec.Sample(), frame.Bytes);
            Assert.Equal(25.5, frame.Values.Last().Number);
        });
    }

    [Theory]
    [InlineData("RX: 0x12, 0Xcd, 0x34, 0x56")]
    [InlineData(@"recv: \x12\xcd\x34\x56")]
    [InlineData("标记  12  cd 34  56;OK")]
    [InlineData("prefix 12\r\n[12:23:34] CD34 56")]
    [InlineData("12\tCD\n34\n56")]
    [InlineData("TX(4):12cd3456")]
    [InlineData("接收：12 CD 34 56")]
    [InlineData("[14:22:33.134]收←◆12 CD\r\n[14:22:33.135]收←◆34 56")]
    [InlineData("[RX] HEX: 12 CD\n[RX] HEX: 34 56")]
    public void DifferentHeadersAndSeparators(string text)
    {
        var (stats, frames) = Read(text, new() { Header = [0x12, 0xcd], FixedLength = 4, Check = "", Fields = [] });
        Assert.Equal(1, stats.Valid);
        Assert.Equal(new byte[] { 0x12, 0xcd, 0x34, 0x56 }, Assert.Single(frames).Bytes);
    }

    [Fact]
    public void RejectsHexLookingLettersInWordsAndDoesNotJoinDirections()
    {
        var spec = new FrameSpec { Header = [0xDE], FixedLength = 3, Check = "", Fields = [] };
        var (stats, frames) = Read("DEBUG Device ID=1234\n[RX] DE 12\n[TX] 34\nRX: DE 56 78", spec);
        Assert.Equal(1, stats.Valid);
        Assert.Equal(1, stats.Incomplete);
        Assert.Equal(new byte[] { 0xde, 0x12 }, frames[0].Bytes);
        Assert.Equal(new byte[] { 0xde, 0x56, 0x78 }, frames[1].Bytes);
    }

    [Fact]
    public void FreshHeaderAfterTruncatedUncheckedRecordStartsANewFrame()
    {
        var spec = new FrameSpec { Header = [0x81, 0x45], FixedLength = 5, Check = "", Fields = [] };
        var (stats, frames) = Read("RX: 81 45 FF\nRX: 81:45:11:22:33\n81 45 20\n30 40", spec);
        Assert.Equal(2, stats.Valid);
        Assert.Equal(1, stats.Incomplete);
        Assert.Equal(["帧不完整", "正常", "正常"], frames.Select(f => f.Status));
        Assert.Equal(new byte[] { 0x81, 0x45, 0x11, 0x22, 0x33 }, frames[1].Bytes);
    }

    [Fact]
    public void DoesNotAssembleDataFromWordsTimestampsOrAssignments()
    {
        const string text = "DEBUG hello FEEDERR ADC=1234, raw=55\n[12:34:56.000] RX: 01 03 04 05";
        var (stats, frames) = Read(text, new() { Header = [0x12, 0x34, 0x56], FixedLength = 4, Check = "", Fields = [] });
        Assert.Empty(frames);
        Assert.Equal(text.Count(c => !char.IsWhiteSpace(c)), stats.IgnoredCharacters);
    }

    [Fact]
    public void ReportsFailedAndTruncatedFramesWithoutSwallowingTheNextPacket()
    {
        var bad = FrameSpec.Sample();
        bad[^1] ^= 1;
        string log = $"{Packet.FormatHex(bad)}\n{Sample[..20]}\n{Sample}\nAA 55 11 22 FF\n{Sample}\nAA 55 00";
        var (stats, frames) = Read(log);
        Assert.Equal(new WireExtraction(2, 1, 0, 3, 0), stats);
        Assert.Equal(["校验失败", "帧不完整", "正常", "帧不完整", "正常", "帧不完整"], frames.Select(f => f.Status));
        Assert.Equal(bad, frames[0].Bytes);
        Assert.Equal(FrameSpec.Sample()[..7], frames[1].Bytes);
        Assert.Equal(5, frames[3].Bytes.Length);
        Assert.Equal(3, frames[5].Bytes.Length);
        Assert.All(frames.Where(f => !f.Valid), f => Assert.Empty(f.Values));
    }

    [Fact]
    public void HonorsEscapingAndKeepsValidHeaderBytesInsidePayload()
    {
        var (stats, frames) = Read("RX: DE 01 7d\nRX: 5D DE 01   DE 01 7D 5E", new()
        {
            Header = [0xDE, 0x01], FixedLength = 5, Check = "", Escaped = true, Fields = []
        });
        Assert.Equal(new WireExtraction(1, 0, 0, 1, 6), stats);
        Assert.Equal(new byte[] { 0xde, 1, 0x7d, 0xde, 1 }, frames[0].Bytes);
        Assert.Equal(new byte[] { 0xde, 1, 0x7e }, frames[1].Bytes);
    }

    [Fact]
    public void ImportedLayoutUsesEmbeddedChecksumAndTwoByteLittleEndianLength()
    {
        var spec = new FrameSpec
        {
            Header = [0xc2, 0xc2, 0xc2, 0xf1], MinimumLength = 10, LengthOffset = 4,
            LengthSize = 2, LittleEndian = true, Adjustment = 0, Check = "",
            WordCheck = new(6, true, CarryMode.Once, true, false), Fields = [],
            Layouts = [new("读取", [new(8, 7)], [new() { Name = "测量值", ByteOffset = 9, Type = ValueTypeCode.UInt8 }])]
        };
        byte[] packet = [.. spec.Header, 10, 0, 0, 0, 7, 42];
        ushort sum = spec.WordCheck.Calculate(packet, 0);
        packet[6] = (byte)sum;
        packet[7] = (byte)(sum >> 8);
        var hex = Packet.FormatHex(packet);
        string invalid = Packet.FormatHex(spec.Header) + " FF FF";
        var (stats, frames) = Read($"TX: {invalid}\nRX: {hex}  {hex}\n{hex[..^2]}00", WirePackage.Parse(WirePackage.Export(spec)));
        Assert.Equal(new WireExtraction(2, 1, 1, 0, 6), stats);
        Assert.Equal(["长度无效", "正常", "正常", "校验失败"], frames.Select(f => f.Status));
        Assert.Equal("读取", frames[1].Layout?.Name);
        Assert.Equal(42, frames[1].Values.Single().Number);
    }

    [Fact]
    public void SmartParseIsIsolatedFromStrictInputAndItsPendingBytes()
    {
        var spec = new FrameSpec();
        var plain = new WireParser(spec);
        List<WireFrame> frames = [];
        plain.Feed(FrameSpec.Sample().AsSpan(0, 4), default, frames.Add);
        Assert.Throws<ArgumentException>(() => CheckAlgorithm.Input("RX: " + Sample, true));
        var summary = WireLogExtractor.Extract(spec, "RX: " + Sample, default, frames.Add);
        Assert.Equal(1, summary.Valid);
        Assert.Equal(4, plain.Pending);
        plain.Feed(FrameSpec.Sample().AsSpan(4), default, frames.Add);
        Assert.Equal([1, 0], frames.Select(f => f.FirstLine));
    }

    [Fact]
    public void SourcePositionsDisambiguateRepeatedPacketsAndExcludeLogPrefixes()
    {
        var text = $"😀 RX: {Sample} ; {Sample}\r\n[12:03:45] RX: {Sample[..8]}\rDEBUG adc=1234\nRX: {Sample[9..]}";
        var (summary, frames) = Read(text);
        Assert.Equal(3, summary.Valid);
        Assert.Equal(text.IndexOf(Sample, StringComparison.Ordinal), Assert.Single(frames[0].SourceRanges).Start);
        Assert.Equal(text.LastIndexOf(Sample, StringComparison.Ordinal), Assert.Single(frames[1].SourceRanges).Start);
        Assert.Equal((2, 4), (frames[2].FirstLine, frames[2].LastLine));
        Assert.Equal([Sample[..8], Sample[9..]], frames[2].SourceRanges.Select(r => text[r.Start..r.End]));
    }

    [Fact]
    public void EscapedAndIncompleteRangesMapToOriginalWireText()
    {
        const string text = @"TX: 0xDE, 0x7D, 0x5E 00   RX: \xDE\x7D";
        var (_, frames) = Read(text, new() { Header = [0xDE], FixedLength = 3, Escaped = true, Check = "", Fields = [] });
        Assert.Equal(new byte[] { 0xDE, 0x7E, 0 }, frames[0].Bytes);
        Assert.Equal("帧不完整", frames[1].Status);
        Assert.Equal(["0xDE, 0x7D, 0x5E 00", @"\xDE\x7D"],
            frames.Select(f => Assert.Single(f.SourceRanges)).Select(r => text[r.Start..r.End]));
    }

    [Theory]
    [InlineData("test.TXT", "utf8")]
    [InlineData("test.Log", "gbk")]
    [InlineData("test.txt", "utf16")]
    public void LogFileBeyondPasteLimitRetainsFullTextAndBytePositions(string file, string encoding)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, file);
            string text = $"{Sample}\r\n设备已启动 {new string('x', WireLogExtractor.MaxCharacters)}\n接收：{Sample}";
            File.WriteAllText(path, text, encoding switch
            {
                "utf16" => System.Text.Encoding.Unicode,
                "gbk" => Charset.Gbk.EncodingFor(true),
                _ => new System.Text.UTF8Encoding(false)
            });
            List<WireFrame> frames = [];
            var result = WireLogExtractor.ExtractFile(new(), path, default, frames.Add);
            Assert.Equal(text, result.Text);
            Assert.Equal(2, result.Summary.Valid);
            Assert.Equal(text.Length, Assert.Single(frames[1].SourceRanges).End);
            Assert.Equal(3, frames[1].FirstLine);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FileRejectsWrongExtensionBinaryAndOversizeWithoutParsingPartialData()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "data.log");
            File.WriteAllText(file, Sample + "\0");
            void Load(string path) => WireLogExtractor.ExtractFile(new(), path, default, _ => Assert.Fail("unexpected frame"));
            Assert.Throws<ArgumentException>(() => Load(file + ".bin"));
            Assert.Throws<InvalidDataException>(() => Load(file));
            using (var enlarged = File.OpenWrite(file)) enlarged.SetLength(WireLogExtractor.MaxFileBytes + 1);
            Assert.Throws<InvalidDataException>(() => Load(file));
            Assert.Throws<OperationCanceledException>(() =>
                WireLogExtractor.ExtractFile(new(), file, default, _ => { }, new(true)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EnforcesPasteLimitAndCancellation()
    {
        Assert.Throws<ArgumentException>(() => Read(new string('F', WireLogExtractor.MaxCharacters + 1)));
        Assert.Throws<OperationCanceledException>(() =>
            WireLogExtractor.Extract(new(), Sample, default, _ => { }, new CancellationToken(true)));
    }
}
