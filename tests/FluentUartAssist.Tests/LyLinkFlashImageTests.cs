using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkFlashImageTests
{
    private const int Flash = 0x08000000;
    private const LyLinkFlashChip F1 = LyLinkFlashChip.STM32F103RC, F4 = LyLinkFlashChip.STM32F407VE;

    [Fact]
    public void BinSnapshotsPreserveTheFileDigestAndExactUnalignedData()
    {
        byte[] bytes = [1, 2, 3];
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        var image = LyLinkFlashImage.Parse("folder/App.BIN", bytes, "0x080007ff");
        bytes[0] = 0;
        var plan = image.Plan(F1);
        image.Blocks[0].Data[1] = 0;
        Assert.Equal("App.BIN", plan.Image.Name);
        Assert.Equal(digest, plan.Image.Digest);
        var block = Assert.Single(plan.Image.Blocks);
        Assert.Equal(Flash + 2047, block.Address);
        Assert.Equal(new byte[] { 1, 2, 3 }, block.Data);
        Assert.Equal(3, plan.DataBytes);
        Assert.Equal(4096, plan.EraseBytes);
        Assert.Equal(new[] { 0, 1 }, plan.Sectors.Select(s => s.Index));
        Assert.Equal(Flash + 4096, plan.Sectors[1].End);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0x")]
    [InlineData("8000000Z")]
    [InlineData("07ffffff")]
    [InlineData("08080000")]
    [InlineData("0807ffff")]
    [InlineData("20000000")]
    [InlineData("ffffffff")]
    public void RejectsAbsentOrInvalidBinAddress(string address) =>
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Parse("x.bin", [1, 2], address));

    [Fact]
    public void RejectsEmptyUnsupportedOversizedOrAmbiguousInputs()
    {
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Parse("x.bin", [], "8000000"));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Parse("x.txt", [1], "8000000"));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Parse("x.bin", new byte[524289], "8000000"));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Load("relative.bin", "8000000"));
        var valid = LyLinkFlashImage.Parse("x.bin", [1], "8000000");
        Assert.Throws<InvalidDataException>(() => valid.Plan((LyLinkFlashChip)55));
        var overlap = valid with { Blocks = [new(Flash, [1, 2]), new(Flash + 1, [2])] };
        Assert.Throws<InvalidDataException>(() => overlap.Plan(F4));
        var fragmented = valid with { Blocks = Enumerable.Range(0, 4097).Select(i => new FlashBlock(Flash + i * 2, [0])).ToArray() };
        Assert.Throws<InvalidDataException>(() => fragmented.Plan(F4));
    }

    [Fact]
    public void UsesActualDeviceCapacityAndTouchesOnlyIntersectedSectors()
    {
        var f1 = LyLinkFlashImage.Parse("app.bin", new byte[256 * 1024], "08000000").Plan(F1);
        Assert.Equal(256 * 1024, f1.Capacity);
        Assert.Equal(f1.Capacity, f1.EraseBytes);
        Assert.Equal(128, f1.Sectors.Length);
        Assert.All(f1.Sectors, s => Assert.Equal(2048, s.Size));
        var f4 = LyLinkFlashImage.Parse("app.bin", new byte[512 * 1024], "08000000").Plan(F4);
        Assert.Equal(512 * 1024, f4.Capacity);
        Assert.Equal(f4.Capacity, f4.EraseBytes);
        Assert.Equal(new[] { 0, 16, 32, 48, 64, 128, 256, 384 }, f4.Sectors.Select(s => (s.Address - Flash) / 1024));
        Assert.Equal(new[] { 16, 16, 16, 16, 64, 128, 128, 128 }, f4.Sectors.Select(s => s.Size / 1024));
        var last = LyLinkFlashImage.Parse("x.bin", [0x55], "0807ffff");
        Assert.Equal(7, Assert.Single(last.Plan(F4).Sectors).Index);
        Assert.Throws<InvalidDataException>(() => last.Plan(F1));
        var edge = LyLinkFlashImage.Parse("x.bin", [0x55], "0803ffff");
        Assert.Equal(127, Assert.Single(edge.Plan(F1).Sectors).Index);
        Assert.Equal(5, Assert.Single(edge.Plan(F4).Sectors).Index);
    }

    private static string Record(byte type, ushort address, params byte[] bytes)
    {
        byte[] data = [(byte)bytes.Length, (byte)(address >> 8), (byte)address, type, .. bytes];
        return ":" + Convert.ToHexString(data) + unchecked((byte)-data.Sum(b => (int)b)).ToString("X2");
    }

    private static LyLinkFlashImage Hex(params string[] rows) =>
        LyLinkFlashImage.Parse("sparse.ihex", Encoding.UTF8.GetBytes(string.Join("\r\n", rows)), "");

    [Fact]
    public void IntelHexCoalescesNeighborsWithoutFillingSparseGapsOrTouchingSkippedSectors()
    {
        var image = Hex(Record(4, 0, 8, 0), Record(0, 0x4000, 2), Record(0, 0x3fff, 1),
            Record(0, 0x4010, 3), Record(4, 0, 8, 2), Record(0, 0, 4), Record(5, 0, 8, 0, 0, 1), Record(1, 0));
        Assert.Equal(3, image.Blocks.Length);
        Assert.Equal(new byte[] { 1, 2 }, image.Blocks[0].Data);
        Assert.Equal(Flash + 0x4010, image.Blocks[1].Address);
        Assert.Equal(Flash + 0x20000, image.Blocks[2].Address);
        var plan = image.Plan(F4);
        Assert.Equal(4, plan.DataBytes);
        Assert.Equal(new[] { 0, 1, 5 }, plan.Sectors.Select(s => s.Index));
        Assert.Equal(160 * 1024, plan.EraseBytes);
    }

    [Fact]
    public void IntelHexRejectsChecksumsUnmappedAddressesOverlapsAndDataAfterEof()
    {
        string origin = Record(4, 0, 8, 0), data = Record(0, 0, 1, 2), eof = Record(1, 0);
        Assert.Throws<InvalidDataException>(() => Hex(origin, data[..^2] + "00", eof));
        Assert.Throws<InvalidDataException>(() => Hex(origin, data));
        Assert.Throws<InvalidDataException>(() => Hex(origin, data, eof, data));
        Assert.Throws<InvalidDataException>(() => Hex(origin, data, Record(0, 1, 2), eof));
        Assert.Throws<InvalidDataException>(() => Hex(origin, Record(0, 0xffff, 1, 2), eof));
        Assert.Throws<InvalidDataException>(() => Hex(data, eof));
        Assert.Throws<InvalidDataException>(() => Hex(origin, data, Record(4, 0, 0x20, 0), data, eof));
        Assert.Throws<InvalidDataException>(() => Hex(origin, data, "\0", eof));
    }

    private static void W16(byte[] b, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(offset), value);
    private static void W32(byte[] b, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), value);

    private static byte[] Elf()
    {
        var b = new byte[166];
        "\u007fELF\x01\x01\x01"u8.CopyTo(b);
        W16(b, 16, 2); W16(b, 18, 40); W32(b, 20, 1);
        W32(b, 28, 52); W16(b, 40, 52); W16(b, 42, 32); W16(b, 44, 3);
        void Load(int p, uint offset, uint run, uint load, uint size, uint memory, uint flags)
        {
            W32(b, p, 1); W32(b, p + 4, offset); W32(b, p + 8, run); W32(b, p + 12, load);
            W32(b, p + 16, size); W32(b, p + 20, memory); W32(b, p + 24, flags);
        }
        Load(52, 160, Flash, Flash, 4, 4, 5);
        Load(84, 164, 0x20000000, Flash + 0x4000, 2, 24, 6);
        Load(116, 0, 0x20000018, 0x20000018, 0, 128, 6);
        new byte[] { 1, 2, 3, 4, 5, 6 }.CopyTo(b, 160);
        return b;
    }

    [Theory]
    [InlineData("app.elf")]
    [InlineData("app.AXF")]
    public void StrippedElfWritesOnlyFileBackedLoadBytesIncludingRamInitializers(string name)
    {
        var plan = LyLinkFlashImage.Parse(name, Elf(), "").Plan(F1);
        Assert.Equal(6, plan.DataBytes);
        Assert.Equal(new[] { 0, 8 }, plan.Sectors.Select(s => s.Index));
        Assert.Equal(Flash + 0x4000, plan.Image.Blocks[1].Address);
        Assert.Equal(new byte[] { 5, 6 }, plan.Image.Blocks[1].Data);
    }

    [Theory]
    [InlineData(4, 2u)]
    [InlineData(16, 3u)]
    [InlineData(28, uint.MaxValue)]
    [InlineData(44, 1025u)]
    [InlineData(88, 165u)]
    [InlineData(92, uint.MaxValue)]
    [InlineData(96, 0x08000003u)]
    [InlineData(96, 0x20000000u)]
    [InlineData(96, 0x0807ffffu)]
    [InlineData(96, uint.MaxValue)]
    [InlineData(104, 1u)]
    public void MalformedOrPartlyUnsupportedElfRejectsEntireImage(int offset, uint value)
    {
        var b = Elf();
        W32(b, offset, value);
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Parse("app.elf", b, ""));
    }

    [Fact]
    public void ElfWithOnlyBssIsNotAnImage()
    {
        var b = Elf();
        W32(b, 52, 0);
        W32(b, 84, 0);
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Parse("app.elf", b, ""));
    }

    [Theory]
    [InlineData(F1)]
    [InlineData(F4)]
    public void MixedFilesCanInterleaveWithoutFillingGapsOrErasingTheSameSectorTwice(LyLinkFlashChip chip)
    {
        var elf = LyLinkFlashImage.Parse("App.axf", Elf(), "");
        var hex = Hex(Record(4, 0, 8, 0), Record(0, 8, 7, 8), Record(0, 0x4002, 9), Record(1, 0));
        var bin = LyLinkFlashImage.Parse("Device.bin", [10, 11], "08000004");
        var plan = LyLinkFlashImage.Plan(chip, [hex, bin, elf]);
        Assert.Equal(new[] { 0, 4, 8, 0x4000, 0x4002 }, plan.Image.Blocks.Select(b => b.Address - Flash));
        Assert.Equal(new[] { 0, chip == F1 ? 8 : 1 }, plan.Sectors.Select(s => s.Index));
        Assert.Equal(11, plan.DataBytes);
        Assert.Equal(plan.EraseBytes - 11, plan.PreserveBytes);
        Assert.Equal(plan.PreserveBytes, plan.Ranges.Sum(r => r.PreserveBytes));
        Assert.Equal(chip == F1 ? 2 : 1, plan.Ranges.Length);

        var memory = new LyLinkSimFlash(chip);
        var expected = memory.Bytes.ToArray();
        foreach (var image in new[] { elf, hex, bin })
        {
            foreach (var block in image.Blocks) block.Data.CopyTo(expected, block.Address - Flash);
            image.Blocks[0].Data[0] ^= 0xff;
        }
        var erases = new List<int>();
        using (var session = LyLinkFlashSession.Simulate(plan, memory, false))
            session.Run(default, p => { if (p.Phase == LyLinkFlashPhase.Erase) erases.Add(p.Sector); });
        Assert.Equal(plan.Sectors.Select(s => s.Index), erases);
        Assert.Equal(expected, memory.Bytes.ToArray());
        using var verify = LyLinkFlashSession.Simulate(plan, memory, true);
        verify.Run(default, _ => { });
        Assert.False(verify.EraseRequested || verify.HaltRequested);
    }

    [Fact]
    public void RangesUseActualNonuniformSectorsAndDoNotBridgeUntouchedUnits()
    {
        var a = LyLinkFlashImage.Parse("A.bin", [1, 2, 3], "0800BFFF");
        var b = LyLinkFlashImage.Parse("B.bin", [4, 5, 6], "0800FFFF");
        var c = LyLinkFlashImage.Parse("C.bin", [7, 8], "0807FFFE");
        var plan = LyLinkFlashImage.Plan(F4, [c, b, a]);
        Assert.Equal(new[] { 2, 3, 4, 7 }, plan.Sectors.Select(s => s.Index));
        Assert.Collection(plan.Ranges,
            r => Assert.Equal(new LyLinkFlashRange(2, 4, Flash + 0x8000, Flash + 0x20000, 6), r),
            r => Assert.Equal(new LyLinkFlashRange(7, 7, Flash + 0x60000, Flash + 0x80000, 2), r));
        Assert.Equal(224 * 1024, plan.EraseBytes);
        Assert.Equal(224 * 1024 - 8, plan.PreserveBytes);
        Assert.Equal(96 * 1024 - 6, plan.Ranges[0].PreserveBytes);
        var error = Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, [a, c]));
        Assert.Contains("C.bin", error.Message);
    }

    [Fact]
    public void RejectsOverlapsEvenWhenTheDataMatchesAndNamesAreIdentical()
    {
        var a = LyLinkFlashImage.Parse("A/App.bin", [1, 2], "08000000");
        var b = LyLinkFlashImage.Parse("B/App.bin", [2, 3], "08000001");
        var error = Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, [a, b]));
        Assert.Contains("#1 App.bin", error.Message);
        Assert.Contains("#2 App.bin", error.Message);
        Assert.Contains("0x08000001", error.Message);
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, [a, a]));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1,
            [a, LyLinkFlashImage.Parse("app.elf", Elf(), "")]));
    }

    [Fact]
    public void CombinedDigestIdentifiesPlacementAndBytesInAddressOrderWhileSingleFileRetainsSourceDigest()
    {
        var a = LyLinkFlashImage.Parse("A.bin", [1, 2], "08000000");
        var b = LyLinkFlashImage.Parse("B.bin", [3], "08004000");
        Assert.Equal(a.Digest, LyLinkFlashImage.Plan(F1, [a]).Image.Digest);
        var digest = LyLinkFlashImage.Plan(F1, [a, b]).Image.Digest;
        byte[] data = [0, 0, 0, 8, 2, 0, 0, 0, 1, 2, 0, 0x40, 0, 8, 1, 0, 0, 0, 3];
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), digest);
        Assert.Equal(digest, LyLinkFlashImage.Plan(F1, [b, a]).Image.Digest);
        Assert.NotEqual(digest, LyLinkFlashImage.Plan(F1, [a, b.WithBinAddress("08004001")]).Image.Digest);
        b.Blocks[0].Data[0] ^= 1;
        Assert.NotEqual(digest, LyLinkFlashImage.Plan(F1, [a, b]).Image.Digest);
    }

    [Fact]
    public void ReaddressingIsRestrictedToOneBinAndKeepsIndependentCopies()
    {
        var image = LyLinkFlashImage.Parse("Boot.BIN", [1, 2], "08000000");
        var moved = image.WithBinAddress("0x0807FFFE");
        image.Blocks[0].Data[0] = 0xff;
        Assert.Equal(image.Digest, moved.Digest);
        Assert.Equal(Flash, image.Blocks[0].Address);
        Assert.Equal(Flash + 0x80000, moved.Blocks[0].End);
        Assert.Equal(1, moved.Blocks[0].Data[0]);
        Assert.Throws<InvalidDataException>(() => moved.Plan(F1));
        Assert.Throws<InvalidDataException>(() => image.WithBinAddress("0807FFFF"));
        Assert.Throws<InvalidDataException>(() => image.WithBinAddress("07FFFFFF"));
        Assert.Throws<InvalidDataException>(() => image.WithBinAddress("FFFFFFFF"));
        var hex = Hex(Record(4, 0, 8, 0), Record(0, 8, 7, 8), Record(1, 0));
        Assert.Throws<InvalidDataException>(() => hex.WithBinAddress("08000000"));
        var multi = image with { Blocks = [image.Blocks[0], moved.Blocks[0]] };
        Assert.Throws<InvalidDataException>(() => multi.WithBinAddress("08000000"));
    }

    [Fact]
    public void RejectsOversizedSelectionsInvalidBlocksAndOverflowingAddressesBeforePlanning()
    {
        var first = LyLinkFlashImage.Parse("Boot.bin", [1], "08000000");
        var files = Enumerable.Range(0, LyLinkFlashImage.MaxFiles)
            .Select(i => first.WithBinAddress((Flash + i).ToString("X8"))).ToArray();
        Assert.Equal(files.Length, LyLinkFlashImage.Plan(F1, files).DataBytes);
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, []));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, [.. files, first.WithBinAddress("08000300")]));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, [first, first with { Blocks = [] }]));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1,
            [first, first with { Blocks = [new(int.MaxValue, [1, 2])] }]));
        var parts = Enumerable.Range(1, 4096).Select(i => new FlashBlock(Flash + i * 2, [1])).ToArray();
        var fragmented = new LyLinkFlashImage("App.hex", "test", parts);
        Assert.Equal(4096, fragmented.Plan(F1).DataBytes);
        Assert.Throws<InvalidDataException>(() => LyLinkFlashImage.Plan(F1, [first, fragmented]));
    }
}
