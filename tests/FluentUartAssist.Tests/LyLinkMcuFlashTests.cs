using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkMcuFlashTests
{
    private const int Base = LyLinkFlashImage.FlashBase;
    private const LyLinkFlashChip F1 = LyLinkFlashChip.STM32F103RC, F4 = LyLinkFlashChip.STM32F407VE;

    [Theory]
    [InlineData(F1, 256, 128)]
    [InlineData(F4, 512, 8)]
    public void WholeChipAndEachPresetStayWithinTheDevice(LyLinkFlashChip chip, int kib, int count)
    {
        var all = LyLinkMcuFlashRange.Entire(chip);
        var units = LyLinkMcuFlashRange.Layout(chip);
        Assert.Equal(kib * 1024, all.Length);
        Assert.Equal(count, units.Count);
        int next = all.Address;
        foreach (var unit in units)
        {
            Assert.Equal(next, unit.Address);
            Assert.Equal(unit.End, LyLinkMcuFlashRange.Parse(chip, $"{unit.Address:X}", $"0x{unit.End - 1:X}").End);
            next = unit.End;
        }
        Assert.Equal(all.End, next);
        Assert.Equal(1, LyLinkMcuFlashRange.Parse(chip, $"{next - 1:X}", $"{next - 1:X}").Length);
        Assert.Throws<InvalidDataException>(() => new LyLinkMcuFlashRange(chip, next, 1));
        Assert.Throws<InvalidDataException>(() => new LyLinkMcuFlashRange(chip, next - 1, 2));
    }

    [Theory]
    [InlineData("", "08000002")]
    [InlineData("08000000", "0x")]
    [InlineData("08000004", "08000003")]
    [InlineData("07ffffff", "08000000")]
    [InlineData("08000000", "08040000")]
    [InlineData("08000000", "7fffffff")]
    [InlineData("08000000", "ffffffff")]
    public void InvalidRangesFailBeforeAccess(string first, string last) =>
        Assert.Throws<InvalidDataException>(() => LyLinkMcuFlashRange.Parse(F1, first, last));

    [Fact]
    public void CorruptRangesCannotOverflowOrAddressAnotherRegion()
    {
        foreach (int length in new[] { int.MinValue, -1, 0, int.MaxValue })
            Assert.Throws<InvalidDataException>(() => new LyLinkMcuFlashRange(F4, Base, length));
        Assert.Throws<InvalidDataException>(() => new LyLinkMcuFlashRange(F4, int.MaxValue, 5));
        Assert.Throws<InvalidDataException>(() => new LyLinkMcuFlashRange((LyLinkFlashChip)7, Base, 1));
    }

    [Fact]
    public void IsoHdlcCrcAndUnalignedHexRoundTripAcross64KBoundary()
    {
        var data = "123456789"u8.ToArray();
        var memory = new LyLinkSimFlash(F1);
        var range = new LyLinkMcuFlashRange(F1, Base + 65533, data.Length);
        data.CopyTo(memory.Bytes[65533..]);
        var shot = LyLinkMcuFlashReader.Simulate(range, memory, default);
        memory.Bytes.Clear();
        shot.ToBin()[0] = 0;
        Assert.Equal(0xcbf43926u, shot.Crc32);
        Assert.Equal(data, shot.ToBin());
        var image = LyLinkFlashImage.Parse("backup.hex", Encoding.ASCII.GetBytes(shot.ToHex()), "");
        Assert.Equal(range.Address, Assert.Single(image.Blocks).Address);
        Assert.Equal(data, image.Blocks[0].Data);
        Assert.True(shot.Compare(image).ImageMatches);
        Assert.Throws<ArgumentOutOfRangeException>(() => shot[range.End]);
    }

    [Fact]
    public void ReadingSimulatorPreservesTheProgrammedImageAndBackupIsDetached()
    {
        var image = LyLinkFlashImage.Parse("app.bin", [3, 2, 1], "08007fff");
        var memory = new LyLinkSimFlash(F4);
        using (var job = LyLinkFlashSession.Simulate(image.Plan(F4), memory, false)) job.Run(default, _ => { });
        var old = memory.Bytes.ToArray();
        var shot = LyLinkMcuFlashReader.Simulate(new(F4, Base + 32766, 5), memory, default);
        Assert.True(shot.Compare(image).ImageMatches);
        Assert.Equal(old, memory.Bytes.ToArray());
        Assert.Throws<InvalidDataException>(() => LyLinkMcuFlashReader.Simulate(new(F1, Base, 1), memory, default));
    }

    [Theory]
    [InlineData(F1, 2048, 0)]
    [InlineData(F4, 65536, 3)]
    [InlineData(F4, 131072, 4)]
    public void DifferencesUsePhysicalPartitionsOnlyWhereBothSourcesHaveBytes(LyLinkFlashChip chip, int boundary, int index)
    {
        int middle = Base + boundary;
        var shot = new LyLinkMcuFlash(new(chip, middle - 3, 8), [3, 2, 7, 4, 0, 0, 0, 1], "fixture");
        var reference = new LyLinkFlashImage("test", "", [
            new(middle - 4, [8, 3, 1, 7, 0]), new(middle + 3, [1, 1, 8])]);
        var diff = shot.Compare(reference);
        reference.Blocks[0].Data[2] = 3;
        Assert.Equal(6, diff.Compared);
        Assert.Equal(2, diff.Outside);
        Assert.Equal(3, diff.Different);
        Assert.False(diff.ImageMatches);
        Assert.Equal(middle - 2, diff.First);
        Assert.Equal((byte)1, diff.Expected(middle - 2));
        Assert.Null(diff.Expected(middle + 1));
        Assert.Null(diff.Expected(middle + 5));
        Assert.Equal([index, index + 1], diff.Units.Select(u => u.Sector.Index));
        Assert.Equal([1, 2], diff.Units.Select(u => u.Different));
        Assert.Equal(middle, diff.Units[1].First);
        Assert.Equal(middle, diff.NextDifference(middle - 2, false));
        Assert.Equal(middle, diff.NextDifference(middle + 3, true));
        Assert.Null(diff.NextDifference(middle - 2, true));
        Assert.Null(diff.NextDifference(middle + 3, false));
    }

    [Fact]
    public void MatchingIntersectionCannotPassForFullComparison()
    {
        var shot = new LyLinkMcuFlash(new(F1, Base + 2, 4), [3, 4, 5, 6], "fixture");
        var diff = shot.Compare(LyLinkFlashImage.Parse("a.bin", [1, 2, 3, 4], "08000000"));
        Assert.Equal(2, diff.Compared);
        Assert.Equal(2, diff.Outside);
        Assert.False(diff.ImageMatches);
        Assert.Null(diff.First);
        Assert.Equal(0, diff.Different);
        Assert.Throws<InvalidDataException>(() => shot.Compare(LyLinkFlashImage.Parse("a.bin", [1, 2], "08000000")));
        Assert.Throws<InvalidDataException>(() => shot.Compare(LyLinkFlashImage.Parse("a.bin", [1], "08040000")));
    }

    [Fact]
    public async Task ExportCanBeReopenedAndCancellationPreservesOldFile()
    {
        string dir = Directory.CreateTempSubdirectory("ly-mcu-").FullName;
        string bin = Path.Combine(dir, "backup.bin"), hex = Path.Combine(dir, "backup.hex");
        try
        {
            var shot = LyLinkMcuFlashReader.Simulate(new(F4, Base + 123, 131071), new(F4), default);
            await shot.SaveAsync(bin, default);
            await shot.SaveAsync(hex, default);
            Assert.Equal(shot.ToBin(), await File.ReadAllBytesAsync(bin));
            Assert.True(shot.Compare(LyLinkFlashImage.Load(hex, "")).ImageMatches);
            await File.WriteAllBytesAsync(bin, [7]);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shot.SaveAsync(bin, new(true)));
            Assert.Equal(new byte[] { 7 }, await File.ReadAllBytesAsync(bin));
            await Assert.ThrowsAsync<InvalidDataException>(() => shot.SaveAsync(bin + ".txt", default));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            File.Delete(bin);
            File.Delete(hex);
            Directory.Delete(dir);
        }
    }

    // The pipe accepts only the non-destructive SWD setup and read operations.
    // Any command to write target memory, halt the core or reset is a test failure.
    private sealed class Wire(bool f1) : LyLinkDapUsb.IPipes
    {
        public readonly LyLinkFlashChip Chip = f1 ? F1 : F4;
        public LyLinkTargetInfo Info => new(Chip.ToString(), 0x1ba01477, f1 ? 0x411fc231u : 0x410fc241u, 0x20000000, 49152);
        public int Disconnects, ReadBytes;
        public bool Protected, Busy, Changed, Lost, WrongSize;
        private uint _tar;
        private byte[] _response = [];

        public LyLinkDapUsb Connect() => LyLinkDapUsb.Connect("TEST", 1000, _ => this);
        private uint Register(uint address) => address switch
        {
            0xe000ed00 => Info.CpuId,
            0xe0042000 => f1 ? 0x414u : 0x413u,
            0x1ffff7e0 when f1 => WrongSize ? 512u : 256u,
            0x1fff7a20 when !f1 => (WrongSize ? 1024u : 512u) << 16,
            0x1ffff7e8 or 0x1ffff7ec or 0x1ffff7f0 when f1 => Changed ? 111 : address,
            0x1fff7a10 or 0x1fff7a14 or 0x1fff7a18 when !f1 => Changed ? 111 : address,
            0x4002201c when f1 => Protected ? 2u : 0,
            0x40023c14 when !f1 => Protected ? 0x00ff5501u : 0x00ffaa01u,
            0x4002200c when f1 => Busy ? 1u : 0,
            0x40023c0c when !f1 => Busy ? 0x10000u : 0,
            _ => BitConverter.ToUInt32(Bytes(address, 4))
        };

        private byte[] Bytes(uint start, int length)
        {
            Assert.True((start & 3) == 0 && (start & 1023) + length <= 1024);
            Assert.True(start >= Base && start + length <= LyLinkMcuFlashRange.Entire(Chip).End);
            ReadBytes += length;
            if (Lost) throw new IOException("lost");
            return Enumerable.Range(0, length).Select(i => (byte)(start + i)).ToArray();
        }

        private byte[] Reply(byte[] request)
        {
            switch (request)
            {
                case [0, 3]: return [0, 4, .. "TEST"u8];
                case [0, 2]: return [0, 9, .. "CMSIS-DAP"u8];
                case [0, 9]: return [0, 0];
                case [0, 0xff]: return [0, 2, 0, 2];
                case [2, 1]: return [2, 1];
                case [3]: Disconnects++; return [3, 0];
                case [4 or 8 or 0x11 or 0x12 or 0x13, ..]: return [request[0], 0];
                case [5, 0, 1, 2]: return [5, 1, 1, .. BitConverter.GetBytes(Info.DpId)];
                case [5, 0, 1, 6]: return [5, 1, 1, 0, 0, 0, 0xf0];
                case [5, 0, 2, 8, 0, 0, 0, 0, 4, 0, 0, 0, 0x50]: return [5, 2, 1];
                case [5, 0, 3, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _, 15]:
                    return [5, 3, 1, .. BitConverter.GetBytes(Register(BitConverter.ToUInt32(request, 9)))];
                case [5, 0, 2, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _]:
                    _tar = BitConverter.ToUInt32(request, 9);
                    return [5, 2, 1];
                case [6, 0, var count, 0, 15]:
                    return [6, count, 0, 1, .. Bytes(_tar, count * 4)];
                default: throw new InvalidDataException("Unexpected SWD command " + Convert.ToHexString(request));
            }
        }

        public int Write(byte[] request, int timeoutMs)
        {
            _response = Reply(request);
            return request.Length;
        }

        public int Read(byte[] buffer, int timeoutMs)
        {
            _response.CopyTo(buffer, 0);
            return _response.Length;
        }

        public void Dispose() { }

        public LyLinkMcuFlash Read(LyLinkMcuFlashRange range, CancellationToken token = default, Action<int>? report = null)
        {
            using var usb = Connect();
            return LyLinkMcuFlashReader.Read(range, usb, Info, 500000, () => { }, token, report);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SwdReadsOnlyCoveringWordsAndNeverWritesEvenAtChipEnd(bool f1)
    {
        var wire = new Wire(f1);
        int end = LyLinkMcuFlashRange.Entire(wire.Chip).End;
        var progress = new List<int>();
        var result = wire.Read(new(wire.Chip, end - 2051, 2049), report: progress.Add);
        Assert.Equal(2052, wire.ReadBytes);
        Assert.Equal(2049, progress[^1]);
        Assert.Equal(Enumerable.Range(end - 2051, 2049).Select(i => (byte)i), result.ToBin());
        Assert.Equal(255, wire.Read(new(wire.Chip, end - 1, 1))[end - 1]);
        Assert.Equal(2, wire.Disconnects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProtectionOrWrongCapacityBlocksReadWithoutUnlocking(bool f1)
    {
        var wire = new Wire(f1) { Protected = true };
        var range = new LyLinkMcuFlashRange(wire.Chip, Base, 64);
        Assert.Throws<InvalidOperationException>(() => wire.Read(range));
        wire.Protected = false;
        wire.Busy = true;
        Assert.Throws<InvalidOperationException>(() => wire.Read(range));
        wire.Busy = false;
        wire.WrongSize = true;
        Assert.Throws<InvalidDataException>(() => wire.Read(range));
        Assert.Equal(0, wire.ReadBytes);
        Assert.Equal(3, wire.Disconnects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HotSwapCancellationOrUsbLossCannotProducePartialBackup(bool f1)
    {
        var wire = new Wire(f1);
        var range = new LyLinkMcuFlashRange(wire.Chip, Base, 2056);
        Assert.Throws<InvalidDataException>(() => wire.Read(range, report: bytes => wire.Changed = bytes == range.Length));
        wire.Changed = false;
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => wire.Read(range, stop.Token, _ => stop.Cancel()));
        Assert.Equal(2, wire.Disconnects);
        wire.Lost = true;
        Assert.Throws<IOException>(() => wire.Read(range));
        wire.Lost = false;
        Assert.Equal(range.Length, wire.Read(range).ToBin().Length);
        Assert.Equal(3, wire.Disconnects);
    }
}
