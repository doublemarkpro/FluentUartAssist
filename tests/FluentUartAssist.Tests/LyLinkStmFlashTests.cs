using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkStmFlashTests
{
    private const LyLinkFlashChip F1 = LyLinkFlashChip.STM32F103RC, F4 = LyLinkFlashChip.STM32F407VE;
    private const uint Halt = 0xE000EDF0;
    private static readonly LyLinkFlashSector Page = new(62, 0x0801F000, 2048);
    private static readonly LyLinkFlashSector Sector = new(5, 0x08020000, 128 * 1024);

    // Model only the relevant registers. Any unexpected address, mass erase,
    // reset, option write or flash write outside the confirmed sector fails.
    private sealed class Bus : ILyLinkFlashBus
    {
        public readonly Dictionary<uint, uint> Reg = [];
        public readonly List<(uint Address, uint Value, int Width)> Writes = [];
        public readonly uint Base, Lock, Uid;
        public readonly LyLinkFlashSector Unit;
        public uint Cr => Base + 16;
        public uint Sr => Base + 12;
        public uint ProgramError;
        public bool IgnoreLock;
        public Action? AfterWrite;
        private readonly bool _f1;
        private bool _firstKey;

        public Bus(LyLinkFlashChip chip)
        {
            _f1 = chip == F1;
            Base = _f1 ? 0x40022000u : 0x40023C00u;
            Lock = _f1 ? 128u : 1u << 31;
            Unit = _f1 ? Page : Sector;
            Uid = _f1 ? 0x1FFFF7E8u : 0x1FFF7A10u;
            Reg[0xE000ED00] = _f1 ? 0x411FC231u : 0x410FC241u;
            Reg[0xE0042000] = _f1 ? 0x10000414u : 0x10000413u;
            Reg[Uid] = 101;
            Reg[Uid + 4] = 202;
            Reg[Uid + 8] = 303;
            Reg[Cr] = Lock;
            Reg[Sr] = 0;
            Reg[Halt] = 0;
            if (_f1)
            {
                Reg[0x1FFFF7E0] = 0xCAFE0100;
                Reg[0x40021000] = 3;
                Reg[Base + 28] = 0;
                Reg[Base + 32] = uint.MaxValue;
            }
            else
            {
                Reg[0x1FFF7A20] = 0x02001234;
                Reg[Base + 20] = 0x0FFFAAFD;
                Reg[Base] = 0x705;
            }
        }

        public uint Read32(uint address) => Reg[address];

        public void Write32(uint address, uint value, int width = 4)
        {
            Writes.Add((address, value, width));
            if (address == Halt)
            {
                Assert.Equal(0xA05F0003u, value);
                Reg[Halt] = 1u << 17;
                return;
            }
            if (address == Base + 4)
            {
                Assert.Equal(_firstKey ? 0xCDEF89ABu : 0x45670123u, value);
                if (_firstKey) Reg[Cr] = 0;
                _firstKey = !_firstKey;
            }
            else if (!_f1 && address == Base) Reg[Base] = value;
            else if (address == Sr) Reg[Sr] &= ~value;
            else if (address == Cr)
            {
                Assert.Equal(0u, value & 4u);
                if (value != Lock || !IgnoreLock) Reg[Cr] = value;
            }
            else if (_f1 && address == Base + 20) Assert.Equal((uint)Unit.Address, value);
            else
            {
                Assert.Equal(1u, Reg[Cr]);
                Assert.Equal(_f1 ? 2 : 1, width);
                Assert.InRange(address, (uint)Unit.Address, (uint)(Unit.End - width));
                Reg[Sr] = ProgramError;
                AfterWrite?.Invoke();
            }
        }
    }

    [Theory]
    [InlineData(F1)]
    [InlineData(F4)]
    public void PreflightIsReadOnlyAndEachOperationUsesTheExpectedWidthAndSector(LyLinkFlashChip chip)
    {
        var bus = new Bus(chip);
        using var target = new LyLinkStmFlash(bus, chip);
        var id = target.Identify();
        target.CheckProtection([bus.Unit]);
        Assert.Empty(bus.Writes);
        target.Begin();
        Assert.Equal(id, target.Identify());
        target.Erase(bus.Unit);
        target.Program(bus.Unit.Address, [0x12, 0x34, 0xFF, 0xFF], default);
        target.Finish();
        Assert.Equal(bus.Lock, bus.Reg[bus.Cr]);
        Assert.Equal(1u << 17, bus.Reg[Halt]);
        var values = bus.Writes.Where(w => w.Address >= 0x08000000 && w.Address < 0x08080000).ToArray();
        uint start = (uint)bus.Unit.Address;
        if (chip == F1)
        {
            Assert.Contains((bus.Cr, 0x42u, 4), bus.Writes);
            Assert.Equal((start, 0x3412u, 2), Assert.Single(values));
        }
        else
        {
            Assert.Contains((bus.Cr, 0x1002Au, 4), bus.Writes);
            Assert.Equal([(start, 0x12u, 1), (start + 1, 0x34u, 1)], values);
            Assert.Equal([0x105u, 0x1905u, 0x105u, 0x705u],
                bus.Writes.Where(w => w.Address == bus.Base).Select(w => w.Value));
        }
    }

    [Theory]
    [InlineData(F1, 0x40022020u, 0x7FFFFFFFu)] // WRP31 protects page 62.
    [InlineData(F1, 0x4002201Cu, 2u)]
    [InlineData(F1, 0x4002201Cu, 1u)]
    [InlineData(F1, 0x40021000u, 1u)]
    [InlineData(F4, 0x40023C14u, 0x0FDF_AAFDu)] // nWRP sector 5.
    [InlineData(F4, 0x40023C14u, 0x0FFF_55FDu)]
    [InlineData(F4, 0x40023C0Cu, 0x10000u)]
    [InlineData(F4, 0x40023C10u, 0u)]
    public void UnreadyOrProtectedTargetNeverReceivesEvenAHalt(LyLinkFlashChip chip, uint register, uint value)
    {
        var bus = new Bus(chip);
        using var target = new LyLinkStmFlash(bus, chip);
        target.CheckProtection([bus.Unit]);
        bus.Reg[register] = value;
        Assert.Throws<InvalidOperationException>(target.Begin);
        Assert.Empty(bus.Writes);
    }

    [Theory]
    [InlineData(F1, 0x1FFFF7E0u)]
    [InlineData(F1, 0xE0042000u)]
    [InlineData(F4, 0x1FFF7A20u)]
    [InlineData(F4, 0xE000ED00u)]
    public void RejectsIdentityMismatchWithoutWrites(LyLinkFlashChip chip, uint register)
    {
        var bus = new Bus(chip);
        using var target = new LyLinkStmFlash(bus, chip);
        bus.Reg[register] = 0;
        Assert.Throws<InvalidDataException>(() => target.Identify());
        Assert.Empty(bus.Writes);
    }

    [Fact]
    public void CleanupNeverWritesToAReplacementBoard()
    {
        var bus = new Bus(F4);
        var target = new LyLinkStmFlash(bus, F4);
        target.CheckProtection([Sector]);
        target.Begin();
        int before = bus.Writes.Count;
        bus.Reg[bus.Uid]++;
        Assert.Throws<InvalidDataException>(() => target.Erase(Sector));
        target.Dispose();
        Assert.Equal(before, bus.Writes.Count);
    }

    [Theory]
    [InlineData(F1)]
    [InlineData(F4)]
    public void RefusesInventedSectorBoundariesAndWritesOutsideTheErasedUnit(LyLinkFlashChip chip)
    {
        var bus = new Bus(chip);
        using var target = new LyLinkStmFlash(bus, chip);
        Assert.Throws<InvalidDataException>(() => target.CheckProtection([bus.Unit with { Size = 4 }]));
        Assert.Throws<InvalidOperationException>(target.Begin);
        Assert.Empty(bus.Writes);
        target.CheckProtection([bus.Unit]);
        target.Begin();
        target.Erase(bus.Unit);
        int before = bus.Writes.Count;
        Assert.Throws<InvalidDataException>(() => target.Program(bus.Unit.End, new byte[4], default));
        Assert.Throws<InvalidOperationException>(() => target.Erase(bus.Unit));
        Assert.Equal(before, bus.Writes.Count);
    }

    [Theory]
    [InlineData(F1, false)]
    [InlineData(F4, false)]
    [InlineData(F1, true)]
    [InlineData(F4, true)]
    public void CancellationOrStatusErrorStopsProgrammingAndRelocks(LyLinkFlashChip chip, bool cancel)
    {
        var bus = new Bus(chip);
        using var stop = new CancellationTokenSource();
        int count = 0;
        bus.AfterWrite = () => { count++; if (cancel) stop.Cancel(); };
        if (!cancel) bus.ProgramError = 0x10;
        using (var target = new LyLinkStmFlash(bus, chip))
        {
            target.CheckProtection([bus.Unit]);
            target.Begin();
            target.Erase(bus.Unit);
            void Write() => target.Program(bus.Unit.Address, [1, 2, 3, 4], stop.Token);
            if (cancel) Assert.Throws<OperationCanceledException>(Write);
            else Assert.Throws<IOException>(Write);
            Assert.Throws<InvalidOperationException>(Write);
        }
        Assert.Equal(1, count);
        Assert.Equal(bus.Lock, bus.Reg[bus.Cr]);
        if (chip == F4) Assert.Equal(0x705u, bus.Reg[bus.Base]);
    }

    [Fact]
    public void ResetAfterPreflightStopsBeforeErase()
    {
        var bus = new Bus(F1);
        using var target = new LyLinkStmFlash(bus, F1);
        target.CheckProtection([Page]);
        target.Begin();
        bus.Reg[Halt] |= 1u << 25;
        int before = bus.Writes.Count;
        Assert.Throws<IOException>(() => target.Erase(Page));
        Assert.Equal(before, bus.Writes.Count);
    }

    [Theory]
    [InlineData(F1, 0u)]
    [InlineData(F1, (1u << 17) | (1u << 25))]
    [InlineData(F4, 0u)]
    [InlineData(F4, (1u << 17) | (1u << 25))]
    public void ResetOrResumeDuringFinalReadbackRelocksButFailsEvenWithoutCaches(LyLinkFlashChip chip, uint status)
    {
        var bus = new Bus(chip);
        if (chip == F4) bus.Reg[bus.Base] &= ~0x600u;
        using var target = new LyLinkStmFlash(bus, chip);
        target.CheckProtection([bus.Unit]);
        target.Begin();
        target.Erase(bus.Unit);
        target.Program(bus.Unit.Address, [1, 2, 3, 4], default);
        bus.Reg[Halt] = status;
        Assert.Throws<IOException>(target.Finish);
        Assert.Equal(bus.Lock, bus.Reg[bus.Cr]);
    }

    [Fact]
    public void BusyTimeoutDoesNotReplayOrProgramTheRestOfTheBlock()
    {
        var bus = new Bus(F1) { ProgramError = 1 }; // BSY never clears.
        using var target = new LyLinkStmFlash(bus, F1);
        target.CheckProtection([Page]);
        target.Begin();
        target.Erase(Page);
        int count = 0;
        bus.AfterWrite = () => count++;
        Assert.Throws<TimeoutException>(() => target.Program(Page.Address, [1, 2, 3, 4], default));
        Assert.Equal(1, count);
        int before = bus.Writes.Count;
        Assert.Throws<IOException>(target.Finish);
        Assert.Equal(before, bus.Writes.Count); // Never write CR while the controller is busy.
        bus.Reg[bus.Sr] = 0;
        target.Finish();
        Assert.Equal(bus.Lock, bus.Reg[bus.Cr]);
    }

    [Fact]
    public void ExplicitFinishReportsLockFailureRatherThanReturningSuccess()
    {
        var bus = new Bus(F1) { IgnoreLock = true };
        using var target = new LyLinkStmFlash(bus, F1);
        target.CheckProtection([Page]);
        target.Begin();
        Assert.Throws<IOException>(target.Finish);
    }
}
