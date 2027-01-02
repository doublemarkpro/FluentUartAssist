using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LyLinkMemoryTests
{
    [Theory]
    [InlineData(LyLinkMemoryType.UInt8, "255", "FF")]
    [InlineData(LyLinkMemoryType.Int8, "-128", "80")]
    [InlineData(LyLinkMemoryType.UInt16, "4660", "3412")]
    [InlineData(LyLinkMemoryType.Int16, "-2", "FEFF")]
    [InlineData(LyLinkMemoryType.UInt32, "4294967295", "FFFFFFFF")]
    [InlineData(LyLinkMemoryType.Int32, "-2147483648", "00000080")]
    [InlineData(LyLinkMemoryType.Float32, "25.5", "0000CC41")]
    public void LittleEndianValuesAreExact(LyLinkMemoryType kind, string text, string hex)
    {
        var demo = new LyLinkMemoryDemo();
        var before = demo.Read();
        var edit = before.Prepare(before.Start, text, kind);
        var after = demo.Commit(edit);
        Assert.Equal(hex, Convert.ToHexString(after.Read(after.Start, edit.Width)));
        Assert.Equal(text, after.Format(after.Start, kind));
        Assert.Equal("70", before.Format(before.Start, LyLinkMemoryType.UInt8));
        Assert.Equal(text, demo.Read().Format(before.Start, kind));
        Assert.Throws<InvalidOperationException>(() => demo.Commit(edit));
    }

    [Theory]
    [InlineData(LyLinkMemoryType.Hex, "GG")]
    [InlineData(LyLinkMemoryType.Hex, "ABC")]
    [InlineData(LyLinkMemoryType.UInt8, "256")]
    [InlineData(LyLinkMemoryType.Int8, "-129")]
    [InlineData(LyLinkMemoryType.UInt16, "-1")]
    [InlineData(LyLinkMemoryType.Int16, "32768")]
    [InlineData(LyLinkMemoryType.UInt32, "4294967296")]
    [InlineData(LyLinkMemoryType.Int32, "-2147483649")]
    [InlineData(LyLinkMemoryType.Float32, "NaN")]
    [InlineData(LyLinkMemoryType.Float32, "Infinity")]
    [InlineData(LyLinkMemoryType.Float32, "1,2")]
    public void TypedEntryRejectsOverflowOrInvalidInput(LyLinkMemoryType kind, string text) =>
        Assert.Throws<ArgumentException>(() => LyLinkMemory.Encode(text, kind));

    [Fact]
    public void SearchIncludesUnalignedOverlappingPatternsAndText()
    {
        var snap = new LyLinkMemoryDemo().Read();
        Assert.Equal([snap.Start + 0x40, snap.Start + 0x94], snap.Find(LyLinkMemory.Encode("SENSOR", LyLinkMemoryType.Text)));
        Assert.Contains(snap.Start + 0x28, snap.Find([0, 0, 0]));
        Assert.Contains(snap.Start + 0x29, snap.Find([0, 0, 0]));
        Assert.Contains(snap.Start + 0x20, snap.Find(LyLinkMemory.Encode("600", LyLinkMemoryType.UInt32)));
        Assert.Throws<ArgumentException>(() => snap.Find([]));
        Assert.Throws<ArgumentException>(() => snap.Find(new byte[257]));
    }

    [Fact]
    public void RejectsUnalignedOrOutOfBoundsEditAndPeripheralAddresses()
    {
        var snap = new LyLinkMemoryDemo().Read();
        Assert.Throws<ArgumentException>(() => snap.Prepare(snap.Start + 1, "11 22", LyLinkMemoryType.Hex));
        Assert.Throws<ArgumentException>(() => snap.Prepare(snap.Start + 2, "12345", LyLinkMemoryType.UInt32));
        Assert.Throws<ArgumentException>(() => snap.Prepare(snap.Start, "11 22 33", LyLinkMemoryType.Hex));
        Assert.Throws<ArgumentException>(() => snap.Prepare(snap.Start, "Hi", LyLinkMemoryType.Text));
        Assert.Throws<ArgumentException>(() => snap.Prepare(snap.End, "00", LyLinkMemoryType.Hex));
        Assert.Throws<ArgumentException>(() => snap.Prepare(0x40000000, "12", LyLinkMemoryType.Hex));
        Assert.Throws<ArgumentException>(() => snap.Prepare(0x08000000, "AA", LyLinkMemoryType.Hex));
        Assert.Throws<ArgumentException>(() => snap.Prepare(0xE000ED00, "12", LyLinkMemoryType.Hex));
        Assert.Throws<ArgumentException>(() => snap.Read(0xfffffffc, 100));
        Assert.Equal("—", snap.Format(snap.End - 1, LyLinkMemoryType.UInt16));
        Assert.Equal(1, snap.Prepare(snap.End - 1, "01", LyLinkMemoryType.Hex).Width);
    }

    private sealed class Board(bool f1 = true) : LyLinkDapUsb.IPipes
    {
        public readonly byte[] Data = Enumerable.Range(0, 2052).Select(i => (byte)i).ToArray();
        public LyLinkTargetInfo Info => new(f1 ? "STM32F103RC" : "STM32F407VE", 0x1BA01477,
            f1 ? 0x411fc231u : 0x410fc241u, 0x20000000, (uint)Data.Length);
        public int Writes, Disconnects, ClosedPipes;
        public bool Replaced, LostAck, Mismatch, DifferentFamily;
        private uint tar;
        private byte[] reply = [];

        private byte[] Bytes(uint address, int length)
        {
            Assert.True(Info.ContainsRam(address, length));
            Assert.True((address & 3) == 0 && (address & 1023) + length <= 1024);
            return Data.AsSpan((int)(address - Info.RamStart), length).ToArray();
        }
        private uint Read32(uint address) => address switch
        {
            0xe000ed00 => Info.CpuId,
            0xe0042000 => DifferentFamily ? 0x415u : f1 ? 0x414u : 0x413u,
            0x1ffff7e0 when f1 => 256,
            0x1fff7a20 when !f1 => 512u << 16,
            0x1ffff7e8 or 0x1ffff7ec or 0x1ffff7f0 when f1 => Replaced ? 123u : address,
            0x1fff7a10 or 0x1fff7a14 or 0x1fff7a18 when !f1 => Replaced ? 123u : address,
            _ => BitConverter.ToUInt32(Bytes(address, 4))
        };

        private byte[] Exchange(byte[] command)
        {
            switch (command)
            {
                case [0, 3]: return [0, 4, .. "TEST"u8];
                case [0, 2]: return [0, 9, .. "CMSIS-DAP"u8];
                case [0, 9]: return [0, 0];
                case [0, 0xff]: return [0, 2, 0, 2];
                case [2, 1]: return [2, 1];
                case [3]: Disconnects++; return [3, 0];
                case [4 or 8 or 0x11 or 0x12 or 0x13, ..]: return [command[0], 0];
                case [5, 0, 1, 2]: return [5, 1, 1, .. BitConverter.GetBytes(Info.DpId)];
                case [5, 0, 1, 6]: return [5, 1, 1, 0, 0, 0, 0xf0];
                case [5, 0, 2, 8, 0, 0, 0, 0, 4, 0, 0, 0, 0x50]: return [5, 2, 1];
                case [5, 0, 3, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _, 15]:
                    return [5, 3, 1, .. BitConverter.GetBytes(Read32(BitConverter.ToUInt32(command, 9)))];
                case [5, 0, 2, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _]:
                    tar = BitConverter.ToUInt32(command, 9);
                    return [5, 2, 1];
                case [6, 0, var n, 0, 15]:
                    return [6, n, 0, 1, .. Bytes(tar, n * 4)];
                case [5, 0, 3, 1, var csw, 0, 0, 0x23, 5, _, _, _, _, 13, _, _, _, _]:
                    int size = csw switch { 0x50 => 1, 0x51 => 2, 0x52 => 4, _ => throw new InvalidDataException() };
                    uint address = BitConverter.ToUInt32(command, 9);
                    Assert.True(Info.ContainsRam(address, size));
                    Assert.Equal(0, (int)(address % size));
                    Writes++;
                    if (!Mismatch) command.AsSpan(14 + (int)(address & 3), size).CopyTo(Data.AsSpan((int)(address - Info.RamStart)));
                    if (LostAck) throw new TimeoutException();
                    return [5, 3, 1];
                default: throw new InvalidDataException("Unexpected SWD packet " + Convert.ToHexString(command));
            }
        }

        public int Write(byte[] request, int timeoutMs) { reply = Exchange(request); return request.Length; }
        public int Read(byte[] buffer, int timeoutMs) { reply.CopyTo(buffer, 0); return reply.Length; }
        public void Dispose() => ClosedPipes++;

        public LyLinkMemory ReadMemory(CancellationToken token = default, Action<int>? report = null)
        {
            using var usb = LyLinkDapUsb.Connect("TEST", 1000, _ => this);
            return LyLinkMemoryAccess.Read(usb, Info, 500000, () => { }, token, report);
        }

        public LyLinkMemory Commit(LyLinkMemoryEdit edit, CancellationToken token = default)
        {
            using var usb = LyLinkDapUsb.Connect("TEST", 1000, _ => this);
            return LyLinkMemoryAccess.Commit(usb, Info, edit, 500000, () => { }, token);
        }
    }

    [Theory]
    [InlineData(true, 0, "A0")]
    [InlineData(true, 1, "A1")]
    [InlineData(true, 2, "A2")]
    [InlineData(false, 3, "A3")]
    [InlineData(false, 1022, "FE AB")]
    [InlineData(true, 1024, "AA BB CC DD")]
    [InlineData(false, 2048, "10 20 30 40")]
    public void OnlyTheSelectedLanesAreWrittenOnce(bool f1, uint offset, string hex)
    {
        var board = new Board(f1);
        var snap = board.ReadMemory();
        Assert.Equal(0, board.Writes);
        Assert.Equal(board.Data, snap.Read(snap.Start, snap.Length));
        var expected = board.Data.ToArray();
        LyLinkMemory.Encode(hex, LyLinkMemoryType.Hex).CopyTo(expected, offset);
        var actual = board.Commit(snap.Prepare(snap.Start + offset, hex, LyLinkMemoryType.Hex));
        Assert.Equal(1, board.Writes);
        Assert.Equal(expected, board.Data);
        Assert.Equal(expected, actual.Read(actual.Start, actual.Length));
        Assert.Equal(2, board.Disconnects);
    }

    [Fact]
    public void NeverAcceptsChangedBoardChangedValueSimulatedDataOrCancellation()
    {
        var board = new Board();
        var snap = board.ReadMemory();
        var edit = snap.Prepare(snap.Start + 1, "AE", LyLinkMemoryType.Hex);
        board.Replaced = true;
        Assert.Throws<InvalidOperationException>(() => board.Commit(edit));
        board.Replaced = false;
        board.Data[1] = 123;
        Assert.Throws<InvalidOperationException>(() => board.Commit(edit));
        Assert.ThrowsAny<OperationCanceledException>(() => board.Commit(edit, new(true)));
        var demo = new LyLinkMemoryDemo();
        Assert.Throws<InvalidOperationException>(() => board.Commit(demo.Read().Prepare(snap.Start, "42", LyLinkMemoryType.Hex)));
        Assert.Throws<InvalidOperationException>(() => demo.Commit(edit));
        Assert.Equal(0, board.Writes);
    }

    [Fact]
    public void InvalidOrUnsupportedMemoryMapAndWrongFamilyAreRejected()
    {
        var board = new Board { DifferentFamily = true };
        Assert.Throws<InvalidDataException>(() => board.ReadMemory());
        foreach (var start in new uint[] { 0x08000000, 0x22000000, 0x40000000, 0xE000ED00, 0x20000001 })
            Assert.Throws<NotSupportedException>(() => LyLinkMemoryAccess.CheckTarget(board.Info with { RamStart = start }));
        Assert.Throws<NotSupportedException>(() => LyLinkMemoryAccess.CheckTarget(board.Info with { RamSize = 512 * 1024 }));
        Assert.Equal(0, board.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostAckAndReadbackMismatchNeverRepeatAWrite(bool ackLost)
    {
        var board = new Board { LostAck = ackLost, Mismatch = !ackLost };
        var snap = board.ReadMemory();
        var change = snap.Prepare(snap.Start, "AA", LyLinkMemoryType.Hex);
        Assert.Throws<IOException>(() => board.Commit(change));
        Assert.Equal(1, board.Writes);
        // The transport discards its pipe immediately after a timeout. Never issue a command on that pipe again.
        Assert.Equal(ackLost ? 1 : 2, board.Disconnects);
        Assert.Equal(2, board.ClosedPipes);
    }

    [Fact]
    public void CancellingOrSwappingMidReadDoesNotReturnPartialData()
    {
        var board = new Board();
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => board.ReadMemory(stop.Token, _ => stop.Cancel()));
        Assert.Throws<InvalidDataException>(() => board.ReadMemory(report: _ => board.Replaced = true));
        Assert.Equal(0, board.Writes);
        Assert.Equal(2, board.Disconnects);
    }
}
