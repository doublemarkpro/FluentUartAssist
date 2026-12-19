using System.Text;
using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class WirePackageTests
{
    private static FrameSpec Demo => new()
    {
        Name = "气象站", Header = [0xD3, 0x7F], MinimumLength = 8, LengthOffset = 2, Adjustment = 0,
        Check = "", WordCheck = new(3, false, CarryMode.Repeat, true, true), HighFirst = true,
        Fields = [new() { Name = "通道", Type = ValueTypeCode.UInt8, ByteOffset = 5, Display = WireDisplay.Hex }],
        Layouts = [
            new("温度", [new(5, 0x80, 0xF0), new(6, 2)], [
                new() { Name = "值", Type = ValueTypeCode.Int16, ByteOffset = 7, Order = "BA", Scale = 0.1 }
            ]),
            new("气压", [new(5, 0x80, 0xF0)], [
                new() { Name = "值", Type = ValueTypeCode.Float32, ByteOffset = 7 }
            ])
        ]
    };

    private static byte[] Frame(params byte[] payload)
    {
        byte[] bytes = [0xD3, 0x7F, (byte)(5 + payload.Length), 0, 0, .. payload];
        var sum = Demo.WordCheck!.Calculate(bytes, 0);
        bytes[3] = (byte)(sum >> 8);
        bytes[4] = (byte)sum;
        return bytes;
    }

    [Fact]
    public void RoundTripPreservesBranchesAndMasksWithoutCaptures()
    {
        byte[] file = WirePackage.Export(Demo);
        Assert.Contains("D3 7F", Encoding.UTF8.GetString(file));
        var spec = WirePackage.Parse(file);
        Assert.Equal(file, WirePackage.Export(spec));
        var parser = new WireParser(spec);
        var a = Frame(0x83, 2, 0x88, 0xff);
        List<WireFrame> frames = [];
        parser.Feed(a[..4], default, frames.Add);
        parser.Feed([.. a[4..], .. Frame(0x88, 5, 0x40, 0, 0, 0), .. Frame(0x10, 2, 0)], default, frames.Add);
        Assert.Equal(3, frames.Count);
        Assert.Equal("温度", frames[0].Layout?.Name);
        Assert.Equal("-12", frames[0].Values[1].Text);
        Assert.Equal("气压", frames[1].Layout?.Name);
        Assert.Equal("2", frames[1].Values[1].Text);
        Assert.Null(frames[2].Layout);
        Assert.Equal("通道", Assert.Single(frames[2].Values).Name);
        Assert.Equal(WireDisplay.Hex, spec.Fields[0].Display);
    }

    [Fact]
    public void ShortFramesAndBadChecksumsResynchronize()
    {
        var parser = new WireParser(Demo);
        var bad = Frame(0x80, 2, 0x33, 0x44);
        bad[^1] ^= 1;
        List<WireFrame> frames = [];
        parser.Feed([0xD3, 0x7F, 6, .. bad, .. Frame(0x80, 2, 0)], default, frames.Add);
        Assert.Equal(["长度无效", "校验失败", "正常"], frames.Select(f => f.Status));
        Assert.Empty(frames[1].Values);
        Assert.Equal("长度不足", frames[2].Values[1].Status);
    }

    [Fact]
    public void EmbeddedWordSumSkipsCheckBytesAndHandlesOddEnds()
    {
        var w = new WordChecksum(1, true, CarryMode.Discard, false, false);
        byte[] data = [0x12, 0xaa, 0xbb, 0x34, 0x56];
        Assert.Equal(0x3412, w.Calculate(data, 0));
        Assert.Equal(0x3468, (w with { PadOdd = true }).Calculate(data, 0));
        Assert.Equal(0x1234, (w with { LittleEndian = false }).Calculate(data, 0));
        Assert.Equal(0x5634, w.Calculate(data, 1));
        byte[] overflow = [0, 0, 255, 255, 255, 255, 1, 0];
        var fold = w with { Offset = 0, Carry = CarryMode.Once };
        Assert.Equal(0, fold.Calculate(overflow, 0));
        Assert.Equal(1, (fold with { Carry = CarryMode.Repeat }).Calculate(overflow, 0));
    }

    [Fact]
    public void RejectMalformedAndUnsupportedPackages()
    {
        Assert.Throws<JsonException>(() => WirePackage.Parse("""{"Version":1,"Frame":{}}"""u8));
        Assert.Throws<JsonException>(() => WirePackage.Parse("""{"Version":1,"Frame":{},"Script":"run"}"""u8));
        Assert.Throws<InvalidDataException>(() => WirePackage.Parse(new byte[WirePackage.MaxBytes + 1]));
        var json = Encoding.UTF8.GetString(WirePackage.Export(Demo));
        Assert.Throws<InvalidDataException>(() => WirePackage.Parse(Encoding.UTF8.GetBytes(json.Replace("\"Version\": 1", "\"Version\": 3"))));
        Assert.Throws<ArgumentException>(() => (Demo with { WordCheck = Demo.WordCheck! with { Offset = 4095 } }).Validate());
        Assert.Throws<ArgumentException>(() => (Demo with { Layouts = [new("x", [new(3, 8, 1)], [])] }).Validate());
        Assert.Throws<ArgumentException>(() => (Demo with { Layouts = [new("x", [new(1, 2)], Demo.Fields)] }).Validate());
        Assert.Throws<ArgumentException>(() => (Demo with { Check = "SUM-16" }).Validate());
    }

    [Fact]
    public void ExistingSettingsAndSamplesStillWork()
    {
        var spec = JsonSerializer.Deserialize<FrameSpec>("""{"Header":"qlU=","LengthOffset":4}""")!;
        var parser = new WireParser(WirePackage.Parse(WirePackage.Export(spec)));
        List<WireFrame> frames = [];
        parser.Feed(FrameSpec.Sample(), default, frames.Add);
        Assert.Equal(25.5, Assert.Single(frames).Values[^1].Number);
    }

    [Fact]
    public void ChangingViewReinterpretsOrderedBitsOnly()
    {
        byte[] raw = [0xAB, 0, 0, 0x20, 0x40];
        var field = new PayloadField { Type = ValueTypeCode.UInt32, ByteOffset = 1, Order = "DCBA", Scale = 0.5 };
        var original = field.Decode(raw);
        Assert.Equal("2.5", field.Show(original, raw, WireDisplay.Float).Text);
        Assert.Equal("0x40200000", field.Show(original, raw, WireDisplay.Hex).Text);
        Assert.Equal("1075838976", field.Show(original, raw, WireDisplay.Decimal).Text);
        Assert.Equal("537919488", field.Show(original, raw, WireDisplay.Default).Text);
        Assert.Equal(537919488d, field.Show(original, raw, WireDisplay.Hex).Number);
        Assert.Equal("00 00 20 40", original.Raw);
    }

    [Fact]
    public async Task CsvRetainsBranchAndEngineeringValueAfterViewChange()
    {
        var frames = new List<WireFrame>();
        new WireParser(Demo).Feed(Frame(0x80, 2, 0x88, 0xFF), default, frames.Add);
        var frame = Assert.Single(frames);
        Assert.Equal("0xFF88", frame.Layout!.Fields[0].Show(frame.Values[1], frame.Bytes, WireDisplay.Hex).Text);
        string path = Path.GetTempFileName();
        try
        {
            await using (var csv = new PollCsv(path, true)) csv.Append(frame);
            string result = await File.ReadAllTextAsync(path);
            Assert.Contains("88 FF,\"-12\"", result);
            Assert.Contains("\"温度\"", result);
            Assert.DoesNotContain("0xFF88", result);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FieldDefaultsAndShortWidthsDoNotReadAdjacentBytes()
    {
        var f = new PayloadField { Type = ValueTypeCode.Int16, Display = WireDisplay.Hex, Order = "BA" };
        byte[] bytes = [0xFE, 0xFF, 0, 0];
        var v = f.Decode(bytes);
        Assert.Equal("0xFFFE", f.Show(v, bytes, WireDisplay.Default).Text);
        Assert.Equal("-2", f.Show(v, bytes, WireDisplay.Decimal).Text);
        Assert.Equal(v, f.Show(v, bytes, WireDisplay.Float));
        var g = new PayloadField { Type = ValueTypeCode.UInt64, Order = "HGFEDCBA" };
        byte[] b = BitConverter.GetBytes(0.75);
        Assert.Equal("0.75", g.Show(g.Decode(b), b, WireDisplay.Float).Text);
    }
}
