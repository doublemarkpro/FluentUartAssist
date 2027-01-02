using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkIndependentTests
{
    [Fact]
    public void ImportOfficialDoesNotChargeHolesToPreviousTask()
    {
        const string web = "start_us,end_us,task\r\n0,10,Sensor\r\n20,40,IDLE\r\n40,80,Sensor\r\n";
        var log = LyLinkRtos.FromCsv("\uFEFF" + web);
        var rows = log.Intervals();
        Assert.True(log.FromSimpleTable);
        Assert.Equal(4, rows.Length);
        Assert.Equal(LyLinkRtosGap.Unrecorded, rows[1].Gap);
        Assert.Equal(rows[0].TaskId, rows[3].TaskId);
        Assert.Equal(10, LyLinkRtosWindow.Create(rows).UnknownUs);
        Assert.Equal(web.ReplaceLineEndings(), LyLinkRtos.SimpleCsv(rows));
        Assert.Equal(rows, LyLinkRtos.FromCsv(LyLinkRtos.Csv(rows)).Intervals());
    }

    [Theory]
    [InlineData("0,0,Task")]
    [InlineData("0,3,A\n2,5,B")]
    [InlineData("-1,2,A")]
    [InlineData("0,2,\"a")]
    [InlineData("0,2,")]
    [InlineData("0,9007199254740992,b")]
    [InlineData("1,2,A,B")]
    public void RejectImpossibleIntervals(string rows) =>
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.FromCsv(LyLinkRtos.SimpleHeader + "\n" + rows));

    [Fact]
    public void SimpleExportDoesNotImplyContinuity()
    {
        var rows = LyLinkRtos.FromCsv("start_us,end_us,task\n12,15,温度\n").Intervals();
        Assert.Equal(rows, LyLinkRtos.FromCsv(LyLinkRtos.Csv(rows)).Intervals());
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.SimpleCsv([rows[0], rows[0] with { Segment = 2 }]));
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.SimpleCsv([rows[0] with { Name = "=1234" }]));
    }

    [Fact]
    public void TaskHistoryRetainsOnlyLast16CompleteBatches()
    {
        var s = new LyLinkRtos(false);
        for (int n = 1; n <= 18; n++) s.Push(Encoding.ASCII.GetBytes($"@LY1,B,{n},1,0\n@LY1,T,{n},1,1,1,145,A\n"), n);
        s.Push("@LY1,B,19,2,0\n@LY1,T,19,1,1,2,145,A\n"u8, 19);
        Assert.Equal(16, s.RecentBatches.Count);
        Assert.Equal(3u, s.RecentBatches.First().Batch);
        Assert.Equal(18u, s.RecentBatches.Last().Batch);
    }

    [Fact]
    public void RttReadsOnlyValidatedBuffers()
    {
        var bytes = new byte[512];
        void Word(int pos, uint val) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(pos), val);
        "SEGGER RTT\0"u8.CopyTo(bytes);
        Word(16, 1); Word(20, 1); Word(28, 0x20000080); Word(32, 64); Word(36, 10); Word(40, 61);
        var rtt = LyLinkRtt.Find(bytes, 0x20000000);
        Assert.Contains("13 B", rtt.Up);
        Assert.Equal("未配置", rtt.Down);
        Assert.Throws<InvalidDataException>(() => LyLinkRtt.Find(bytes, 0x20000000, 0x20000004));
        Word(28, 0x40000000);
        Assert.Throws<InvalidDataException>(() => LyLinkRtt.Find(bytes, 0x20000000));
    }

    [Fact]
    public void SavedValuesMustBelongToSameImage()
    {
        LyLinkSymbol v = new("speed", 0x20000004, 4, false, ".bss");
        var image = new LyLinkElf([v], [new(0x08000000, new byte[24])]);
        var list = new LyLinkWatchList(LyLinkWatchList.Identify(image), [new(v, ValueTypeCode.Int32)]);
        Assert.Single(list.Resolve(image));
        Assert.Throws<InvalidDataException>(() => list.Resolve(image with { Symbols = [] }));
        image.FlashSegments[0].Data[0] = 1;
        Assert.Throws<InvalidDataException>(() => list.Resolve(image));
    }

    [Theory]
    [InlineData(0x40000000u)]
    [InlineData(0x20000002u)]
    [InlineData(0x20000400u)]
    public void ManualObservationNeverReadsOutsideBoard(uint address)
    {
        var mcu = new LyLinkTargetInfo("TEST", 1, 2, 0x20000000, 1024);
        var v = new LyLinkWatchVariable(new("x", address, 4, false, "SRAM"), ValueTypeCode.Float32);
        Assert.Throws<InvalidDataException>(() => LyLinkWatchReader.ReadKnownRam(mcu, [v], _ => throw new Exception(), 512));
    }

    [Fact]
    public void ComparisonAlignsByEachFirstRisingEdgeAndRejectsGaps()
    {
        LyLinkWatchPoint P(double t, double y) => new(t, 0, "temp", "u8", 0, y.ToString(), "", y);
        LyLinkWatchPoint[] a = [P(0, 0), P(1, 5), P(2, 8)];
        var ab = LyLinkExperiment.Compare(a, [P(0, 2), P(3, 10), P(5, 11)], true);
        Assert.Equal(new double[] { 0, 0, 1, 2 }, ab.Select(s => s.Seconds));
        Assert.Throws<InvalidDataException>(() => LyLinkExperiment.Compare(a, [P(0, 0) with { Address = 0x20000008 }], false));
        Assert.Throws<InvalidDataException>(() => LyLinkExperiment.Compare(a, [P(0, 0) with { Type = "u32" }], false));
        Assert.Throws<InvalidDataException>(() => LyLinkExperiment.Align([P(1, 0), P(2, 8) with { Gap = true }], true));
    }

    [Fact]
    public void TuneFactorDoesNotChangeActualCommand()
    {
        var t = new LyLinkTune();
        t.Feed("@LY1,V,gain,40,10,90\n"u8, 50);
        t.Authorize(true);
        var write = t.Prepare("gain", 60, 100);
        var payload = t.Validate(write, 100);
        Assert.Equal("@LY1,W,gain,60\n", Encoding.ASCII.GetString(payload));
        t.Sent(write, payload.Length, 100);
        t.Feed("@LY1,V,gain,60,10,90\n"u8, 160);
        Assert.Equal(6d, t.Trend("gain", .1).Last().Value);
        Assert.Equal(60, t.Get("gain")!.Value);
        Assert.Equal(LyLinkTuneResult.Matched, t.Result);
    }

    [Fact]
    public void ReviewNeverMixesDevicesAndRemovesIdentifiers()
    {
        LyLinkMaintenanceSnapshot Make(string sn) => new(sn, "LY-Link", "1.4.97", DateTimeOffset.Now, new Dictionary<string,string> {["n"]="10"});
        var a = Make("abc");
        var json = JsonSerializer.Serialize(new LyLinkReview(a, a));
        Assert.Equal("10", LyLinkReview.Parse(json).Before.Fields["n"]);
        Assert.Throws<InvalidOperationException>(() => LyLinkReview.Parse(JsonSerializer.Serialize(new LyLinkReview(a, Make("other")))));
        Assert.Equal("[设备] [设备] OK", LyLinkReview.ForSharing("abc 01:22:33:44:55:66 OK", ["abc"]));
    }
}
