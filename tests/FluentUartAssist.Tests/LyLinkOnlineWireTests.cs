using System.Buffers.Binary;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

// Only the USB endpoints are replaced. No device enumeration or hardware access.
public sealed class LyLinkOnlineWireTests
{
    private const uint Start = 0x08004000; // page 8 on F1, sector 1 on F4
    private static readonly byte[] Payload = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];

    private sealed class Wire(bool f1) : LyLinkDapUsb.IPipes
    {
        public readonly byte[] Page = Enumerable.Repeat((byte)0xff, f1 ? 2048 : 16384).ToArray();
        public readonly List<int> Lanes = [];
        public bool LoseReply, Closed, Halted;
        public int Writes, Erases, ReadBytes, Disconnects;
        private readonly uint _base = f1 ? 0x40022000u : 0x40023c00u;
        private readonly uint _lock = f1 ? 0x80u : 0x80000000u;
        private uint _control = f1 ? 0x80u : 0x80000000u;
        private uint _tar, _page;
        private byte[] _response = [];
        public bool Locked => _control == _lock;

        public LyLinkDapUsb Connect() => LyLinkDapUsb.Connect("TEST", 3000, _ => this);

        public LyLinkFlashSession Open(LyLinkDapUsb usb, bool verifyOnly, Action? guard = null)
        {
            var chip = f1 ? LyLinkFlashChip.STM32F103RC : LyLinkFlashChip.STM32F407VE;
            var plan = LyLinkFlashImage.Parse("fixture.bin", Payload, "08004001").Plan(chip);
            return LyLinkFlashSession.Open(plan, verifyOnly, usb,
                new(chip.ToString(), 0x1ba01477, f1 ? 0x411fc231u : 0x410fc241u, 0x20000000, 49152),
                500000, guard ?? (() => { }), default);
        }

        private uint Register(uint address) => address switch
        {
            0xe000ed00 => f1 ? 0x411fc231u : 0x410fc241u,
            0xe0042000 => f1 ? 0x414u : 0x413u,
            0xe000edf0 => Halted ? 0x20000u : 0u,
            0x1ffff7e0 when f1 => 256,
            0x1fff7a20 when !f1 => 512u << 16,
            0x1ffff7e8 or 0x1ffff7ec or 0x1ffff7f0 when f1 => address,
            0x1fff7a10 or 0x1fff7a14 or 0x1fff7a18 when !f1 => address,
            0x40021000 when f1 => 3,
            0x4002201c when f1 => 0,
            0x40022020 when f1 => uint.MaxValue,
            0x40023c14 when !f1 => 0x00ffaa01,
            0x40023c00 when !f1 => 0,
            _ when address == _base + 12 => 0,
            _ when address == _base + 16 => _control,
            _ => throw new InvalidOperationException($"Unexpected read {address:X8}")
        };

        private void Store(byte csw, uint address, uint word)
        {
            Writes++;
            if (address >= Start && address < Start + Page.Length)
            {
                Assert.Equal(1u, _control);
                Assert.Equal(1, Erases);
                Assert.Equal(f1 ? 0x51 : 0x50, csw);
                int width = f1 ? 2 : 1, lane = (int)(address & 3);
                Assert.Equal(0, lane % width);
                Lanes.Add(lane);
                BitConverter.GetBytes(word).AsSpan(lane, width).CopyTo(Page.AsSpan((int)(address - Start)));
                return;
            }
            Assert.Equal(0x52, csw);
            if (address == 0xe000edf0 && word == 0xa05f0003) { Halted = true; return; }
            Assert.True(Halted);
            if (address == _base + 4 && word is 0x45670123 or 0xcdef89ab)
            {
                if (word == 0xcdef89ab) _control = 0;
                return;
            }
            Assert.False(Locked);
            if (address == _base + 12) return; // status flags
            if (f1 && address == _base + 20) { _page = word; return; }
            Assert.Equal(_base + 16, address);
            if (word == (f1 ? 0x42u : 0x1000au))
            {
                if (f1) Assert.Equal(Start, _page);
                Page.AsSpan().Fill(0xff);
                Erases++;
            }
            else Assert.True(word is 0 or 1 || word == _lock || word == (f1 ? 2u : 10u));
            _control = word;
        }

        private byte[] Reply(byte[] request)
        {
            uint Word(int i) => BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(i));
            switch (request)
            {
                case [0, 3]: return [0, 4, .. "TEST"u8];
                case [0, 2]: return [0, 9, .. "CMSIS-DAP"u8];
                case [0, 9]: return [0, 0];
                case [0, 0xff]: return [0, 2, 0, 2];
                case [2, 1]: return [2, 1];
                case [3]: Disconnects++; return [3, 0];
                case [4 or 8 or 0x11 or 0x12 or 0x13, ..]: return [request[0], 0];
                case [5, 0, 1, 2]: return [5, 1, 1, 0x77, 0x14, 0xa0, 0x1b];
                case [5, 0, 1, 6]: return [5, 1, 1, 0, 0, 0, 0xf0];
                case [5, 0, 2, 8, 0, 0, 0, 0, 4, 0, 0, 0, 0x50]: return [5, 2, 1];
                case [5, 0, 3, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _, 15]:
                    return [5, 3, 1, .. BitConverter.GetBytes(Register(Word(9)))];
                case [5, 0, 3, 1, var csw, 0, 0, 0x23, 5, _, _, _, _, 13, _, _, _, _]:
                    Store(csw, Word(9), Word(14));
                    return [5, 3, 1];
                case [5, 0, 2, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _]:
                    _tar = Word(9);
                    return [5, 2, 1];
                case [6, 0, var count, 0, 15]:
                    int size = count * 4;
                    Assert.InRange(size, 4, 508);
                    Assert.True((_tar & 1023) + size <= 1024);
                    ReadBytes += size;
                    var data = Page.AsSpan((int)(_tar - Start), size);
                    _tar = 0;
                    return [6, count, 0, 1, .. data];
                default: throw new InvalidOperationException(Convert.ToHexString(request));
            }
        }

        public int Write(byte[] request, int timeoutMs)
        {
            Assert.False(Closed);
            _response = Reply(request);
            return request.Length;
        }

        public int Read(byte[] buffer, int timeoutMs)
        {
            if (LoseReply && Lanes.Count > 0) throw new IOException("USB disconnected");
            _response.CopyTo(buffer, 0);
            return _response.Length;
        }

        public void Dispose() => Closed = true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProgramsActualByteLanesAndVerifiesTheEntirePreservedPage(bool f1)
    {
        var wire = new Wire(f1);
        wire.Page[0] = 0xa5;
        wire.Page[^1] = 0x5a;
        var expected = wire.Page.ToArray();
        Payload.CopyTo(expected, 1);
        using var usb = wire.Connect();
        using (var session = wire.Open(usb, false))
        {
            Assert.Equal(0, wire.Writes);
            session.Run(default, _ => { });
        }
        Assert.Equal(expected, wire.Page);
        Assert.Equal(f1 ? new[] { 0, 2 } : new[] { 0, 1, 2, 3 }, wire.Lanes.Distinct().Order());
        Assert.Equal(wire.Page.Length * 2, wire.ReadBytes);
        Assert.Equal(1, wire.Erases);
        Assert.True(wire.Locked);
        Assert.Equal(1, wire.Disconnects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadOnlyComparesUnalignedImageWithoutAnyTargetWrites(bool f1)
    {
        var wire = new Wire(f1);
        Payload.CopyTo(wire.Page, 1);
        using var usb = wire.Connect();
        using (var session = wire.Open(usb, true)) session.Run(default, _ => { });
        wire.Page[4] ^= 1;
        using (var session = wire.Open(usb, true))
            Assert.Contains("0x08004004", Assert.Throws<InvalidDataException>(() => session.Run(default, _ => { })).Message);
        Assert.Equal(0, wire.Writes);
        Assert.False(wire.Halted);
        Assert.Equal(2, wire.Disconnects);
    }

    [Fact]
    public void LostProgrammingReplyClosesTheTransportWithoutReplayingTheWrite()
    {
        var wire = new Wire(false) { LoseReply = true };
        using var usb = wire.Connect();
        using (var session = wire.Open(usb, false))
            Assert.Throws<IOException>(() => session.Run(default, _ => { }));
        Assert.True(wire.Closed);
        Assert.Single(wire.Lanes);
        Assert.Equal(0, wire.Disconnects);
    }

    [Fact]
    public void ChangedLinkBeforeConfirmationNeverHaltsOrErases()
    {
        var wire = new Wire(true);
        using var usb = wire.Connect();
        bool changed = false;
        using (var session = wire.Open(usb, false, () => { if (changed) throw new IOException("link changed"); }))
        {
            changed = true;
            Assert.Throws<IOException>(() => session.Run(default, _ => { }));
        }
        Assert.Equal(0, wire.Writes);
        Assert.Equal(1, wire.Disconnects);
    }
}
