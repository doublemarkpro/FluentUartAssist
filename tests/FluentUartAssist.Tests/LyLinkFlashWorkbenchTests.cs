using FluentUartAssist.Core;
using Xunit;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FluentUartAssist.Tests;

public class LyLinkFlashWorkbenchTests
{
    const int Start = 0x08000000;

    [Fact]
    public void SurveyDistinguishesSampledUnreadAndVerified()
    {
        var chip = LyLinkFlashChip.STM32F407VE;
        var range = new LyLinkMcuFlashRange(chip, Start, 4096);
        var parts = LyLinkFlashSurvey.Samples(range, 4096);
        Assert.Equal(3, parts.Length);
        var data = parts.Select(p => new FlashBlock(p.Address, Enumerable.Repeat((byte)255, p.Length).ToArray())).ToArray();
        var cells = LyLinkFlashSurvey.Measure(chip, 4096, data);
        Assert.Equal(96, cells[0].Read);
        Assert.NotEqual("全 FF", cells[0].State);
        Assert.Equal("未读", cells[1].State);
        var snapshot = LyLinkMcuFlashReader.Simulate(range, new(chip), default);
        byte[] file = snapshot.ToBin(); file[3400] ^= 0x80;
        var diff = snapshot.Compare(LyLinkFlashImage.Parse("test.bin", file, "08000000"));
        var full = LyLinkFlashSurvey.Measure(chip, 2048, [new(Start, snapshot.ToBin())], diff);
        Assert.Equal(Start + 3400, full[1].First);
        Assert.Contains("test.bin", full[1].Sections);
        Assert.Equal(2048, full[1].Read);
        Assert.Throws<InvalidDataException>(() => LyLinkFlashSurvey.Measure(chip, 2048, [data[0],data[0]]));
    }

    [Fact]
    public void ReportsOnlyVerifiedSectorsAndLocksResetUntilComplete()
    {
        var chip = LyLinkFlashChip.STM32F407VE;
        var image = LyLinkFlashImage.Parse("x.bin", [3, 4, 5], "0800FFFF");
        var memory = new LyLinkSimFlash(chip);
        using var op = LyLinkFlashSession.Simulate(image.Plan(chip), memory, false);
        Assert.Throws<InvalidOperationException>(() => op.CheckCompletedTarget(default));
        op.Run(default, _ => { });
        op.CheckCompletedTarget(default);
        Assert.Equal(2, op.Results.Count);
        Assert.Equal(81920 - 3, op.Results.Sum(s => s.RetainedBytes));
        using var verify = LyLinkFlashSession.Simulate(image.Plan(chip), memory, true);
        verify.Run(default, _ => { });
        Assert.Equal(3, verify.Results.Sum(s => s.CheckedBytes));
        Assert.Throws<InvalidOperationException>(() => verify.CheckCompletedTarget(default));
        var requests = new List<byte[]>();
        new LyLinkClient(cmd => { requests.Add(cmd); return [0x80, 0]; }).ResetTarget();
        Assert.Equal(new byte[] { 0x80, 0x69, 0 }, Assert.Single(requests));
    }

    [Theory]
    [InlineData(8, 255, 1, false, "FF", "超出范围", 2)]
    [InlineData(16, 258, -2, true, "01 02", "01 00", 131)]
    [InlineData(32, 3, -2, false, "03 00 00 00", "01 00 00 00", 3)]
    public void SerialPreviewPreservesEndianAndDetectsWrap(int bits, int initial, int step, bool big, string first, string last, long overflow)
    {
        var result = LyLinkSerialPreview.Create((uint)initial, step, bits, big, 2);
        Assert.Equal(first, result.First);
        Assert.Equal(last, result.Last);
        Assert.Equal(overflow, result.OverflowAt);
        Assert.Null(LyLinkSerialPreview.Create(0, 0, 8, false, 200).OverflowAt);
    }

    static byte[] Uf2(uint address, uint index, uint id = 0xe48bff56)
    {
        byte[] b = new byte[512];
        void Put(int p, uint v) => WriteUInt32LittleEndian(b.AsSpan(p), v);
        Put(0, 0x0A324655); Put(4, 0x9E5D5157); Put(8, 0x2000);
        Put(12, address); Put(16, 256); Put(20, index); Put(24, 2); Put(28, id);
        Put(508, 0x0ab16f30); b[32] = (byte)(index + 1);
        return b;
    }

    [Fact]
    public void Uf2KeepsSparseDataAndRejectsMalformedBlocks()
    {
        var a = Uf2(0x10000000, 0);
        var b = Uf2(0x10000100, 1);
        var block = Assert.Single(LyLinkJobImage.ParseUf2([.. b, .. a], out var id));
        Assert.Equal(0xe48bff56u, id);
        Assert.Equal(512, block.Data.Length);
        Assert.Equal(2, block.Data[256]);
        Assert.Equal(2, LyLinkJobImage.ParseUf2([.. a, .. Uf2(0x10000200, 1)], out _).Length);
        foreach (var bad in new[] { a, Uf2(0x10000001, 1), Uf2(0x10000100, 1, 4) })
            Assert.Throws<InvalidDataException>(() => LyLinkJobImage.ParseUf2([.. a, .. bad], out _));
        Assert.Throws<InvalidDataException>(() => LyLinkFlmInfo.Parse(a));
    }

    [Fact]
    public void StatusAndPreviewDoNotSendWrites()
    {
        var sample = new LyLinkNorSample();
        var sent = new List<byte>();
        var chip = new LyLinkNor(cmd => { sent.Add(cmd[0]); return sample.Exchange(cmd); });
        Assert.Equal(new byte[3], chip.Status(chip.Identify()));
        Assert.Equal(new byte[] { 0x9f, 0x9f, 5, 0x35, 0x15 }, sent);
        var delta = LyLinkNorDelta.Compare(new byte[8192], 0, 4094, 4, [1,0,2,3]);
        Assert.Equal((4094, 1), delta[0]);
        Assert.Equal((4096, 2), delta[1]);
        Assert.Throws<InvalidDataException>(() => LyLinkNorDelta.Compare(new byte[4096], 0, 4095, 2, null));
    }

    [Fact]
    public void VolumeSearchKeepsParentAndHintsAreNotFiles()
    {
        var image = LyLinkFatImage.Example();
        var item = Assert.Single(image.Find("温湿度采样记录.CSV"));
        Assert.Contains("/", item.Path);
        Assert.Equal(image.Root, item.Folders[0]);
        Assert.Empty(LyLinkNameHint.Find("a.txt"u8.ToArray()));
        var name = Assert.Single(LyLinkNameHint.Find("littlefs\0demo.cfg\0"u8.ToArray()));
        Assert.Equal(9, name.Address);
        Assert.Equal("demo.cfg", name.Text);
    }

    [Fact]
    public void CounterSummaryRetainsUnknownValuesAndProtectsCsv()
    {
        var summary = LyLinkBatchSummary.From(new Dictionary<string, string> { ["success"] = "0", ["remaining"] = "2", ["runs_left"] = "8" });
        Assert.Equal("未报告", summary.Left);
        Assert.Equal("未报告", summary.Total);
        Assert.Equal("0", summary.Passed);
        Assert.Equal("\"' =test\"", LyLinkBatchSummary.Cell(" =test"));
    }
}
