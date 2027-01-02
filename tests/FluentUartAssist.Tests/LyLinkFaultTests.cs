using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkFaultTests
{
    static readonly LyLinkTargetInfo Target = new("STM32F407VE", 0x2ba01477, 0x410fc241, 0x20000000, 128 * 1024);
    const uint Dhcsr = 0xe000edf0, Dcrsr = 0xe000edf4, Dcrdr = 0xe000edf8;

    sealed class Bus : ILyLinkFlashBus
    {
        public readonly List<(uint Address, uint Value)> Writes = [];
        readonly LyLinkFaultSnapshot sample = LyLinkFaultSnapshot.Example(false);
        public bool Halted, DebugEnabled, FailRegister, LoseHaltReply, FailResume;
        public Action? OnPause;
        uint register;

        public uint Read32(uint address) => address switch
        {
            Dhcsr => 0x10000u | (Halted ? 0x20002u : 0u) | (DebugEnabled ? 1u : 0u),
            Dcrdr => FailRegister ? throw new IOException("read") : sample.Registers[register],
            0xe000ed28 => sample.Cfsr,
            0xe000ed2c => sample.Hfsr,
            0xe000ed38 => sample.Bfar,
            0xe000ed24 or 0xe000ed30 or 0xe000ed34 => 0,
            >= 0x20001200 and <= 0x2000121c => sample.Frame!.Words[(address - 0x20001200) / 4],
            _ => throw new InvalidOperationException($"Unexpected read {address:X8}")
        };

        public void Write32(uint address, uint value, int width = 4)
        {
            Writes.Add((address, value));
            if (address == Dcrsr && value <= 18 && Halted) { register = value; return; }
            if (address != Dhcsr || width != 4) throw new InvalidOperationException();
            switch (value)
            {
                case 0xa05f0003:
                    Halted = DebugEnabled = true;
                    OnPause?.Invoke();
                    if (LoseHaltReply) throw new TimeoutException();
                    return;
                case 0xa05f0001:
                    if (FailResume) throw new TimeoutException();
                    Halted = false;
                    return;
                case 0xa05f0000: DebugEnabled = false; return;
                default: throw new InvalidOperationException();
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RestoresRunningAndDebugStateWithoutChangingExistingHalt(bool halted, bool debug)
    {
        var bus = new Bus { Halted = halted, DebugEnabled = debug };
        var snap = LyLinkFaultCapture.InspectCore(bus, Target, () => { }, default);
        Assert.Equal(halted, bus.Halted);
        Assert.Equal(debug, bus.DebugEnabled);
        Assert.Equal(halted, snap.WasHalted);
        Assert.Equal("HardFault", snap.Exception);
        Assert.Equal(0x08000516u, snap.Frame!.Pc);
        Assert.Equal("PSP", snap.Frame.Stack);
        Assert.Equal(0x20001220u, snap.Frame.OriginalSp);
        Assert.Contains(snap.Causes(), c => c.Contains("PRECISERR"));
        Assert.Contains(snap.Causes(), c => c.Contains("0x20030000"));
        Assert.Equal(19, bus.Writes.Count(x => x.Address == Dcrsr));
        Assert.Equal(halted ? 0 : debug ? 2 : 3, bus.Writes.Count(x => x.Address == Dhcsr));
    }

    [Fact]
    public void RecoveryRunsAfterFailureCancellationAndLostHaltAcknowledgement()
    {
        var bus = new Bus { FailRegister = true };
        Assert.Throws<IOException>(() => LyLinkFaultCapture.InspectCore(bus, Target, () => { }, default));
        Assert.False(bus.Halted);
        Assert.False(bus.DebugEnabled);
        bus = new() { LoseHaltReply = true };
        Assert.Throws<TimeoutException>(() => LyLinkFaultCapture.InspectCore(bus, Target, () => { }, default));
        Assert.False(bus.Halted);
        using var stop = new CancellationTokenSource();
        bus = new() { OnPause = stop.Cancel };
        Assert.Throws<OperationCanceledException>(() => LyLinkFaultCapture.InspectCore(bus, Target, () => { }, stop.Token));
        Assert.False(bus.Halted);
        Assert.False(bus.DebugEnabled);
    }

    [Fact]
    public void NoWriteOnUnconfirmedLinkAndNoResumeOnDifferentTarget()
    {
        var bus = new Bus();
        Assert.Throws<IOException>(() => LyLinkFaultCapture.InspectCore(bus, Target, () => throw new IOException(), default));
        Assert.Empty(bus.Writes);
        int calls = 0;
        var ex = Assert.Throws<IOException>(() => LyLinkFaultCapture.InspectCore(bus, Target,
            () => { if (++calls > 1) throw new IOException("changed"); }, default));
        Assert.Contains("无法确认", ex.Message);
        Assert.True(bus.Halted);
        Assert.DoesNotContain(bus.Writes, w => w == (Dhcsr, 0xa05f0001u));
        bus = new() { FailResume = true };
        ex = Assert.Throws<IOException>(() => LyLinkFaultCapture.InspectCore(bus, Target, () => { }, default));
        Assert.Contains("无法确认", ex.Message);
    }

    [Theory]
    [InlineData(0xfffffffd, 0x20001201, 0)]
    [InlineData(0xfffffffd, 0x2001fff0, 0)]
    [InlineData(0xfffffff9, 0xfffffffc, 0)]
    [InlineData(0xfffffffd, 0x20001200, 0x1000)]
    [InlineData(0x08000419, 0x20001200, 0)]
    public void UntrustedOrIncompleteStackIsNotRead(uint lr, uint address, uint cfsr)
    {
        var regs = LyLinkFaultSnapshot.Example(false).Registers;
        regs[14] = lr;
        regs[17] = regs[18] = address;
        var snap = LyLinkFaultSnapshot.Decode(Target, regs, 0, cfsr, 0, 123, 456, 0, false,
            _ => throw new InvalidOperationException("unexpected stack read"));
        Assert.Null(snap.Frame);
        Assert.DoesNotContain(snap.Causes(), s => s.Contains("VALID"));
    }

    [Fact]
    public void ExtendedFrameIncludesFloatContextAndPaddingAfterIntegerRegisters()
    {
        var snap = LyLinkFaultSnapshot.Example(true);
        Assert.Contains(snap.Causes(), s => s.Contains("DIVBYZERO"));
        var regs = snap.Registers;
        regs[14] = 0xffffffe9;
        var words = snap.Frame!.Words;
        words[7] |= 512;
        var extended = LyLinkFaultSnapshot.Decode(Target, regs, 0, 0, 0, 0, 0, 0, false,
            address => { Assert.Equal(regs[17], address); return words; });
        Assert.True(extended.Frame!.Extended);
        Assert.Equal(regs[17] + 108u, extended.Frame.OriginalSp);
        Assert.Equal("MSP", extended.Frame.Stack);
        words[7] &= ~0x01000000u;
        Assert.Null(LyLinkFaultSnapshot.Decode(Target, regs, 0, 0, 0, 0, 0, 0, false, _ => words).Frame);
    }

    [Fact]
    public void MatchingComparesEveryImageByteButIgnoresAlignmentPadding()
    {
        var data = Enumerable.Range(1, 17).Select(i => (byte)i).ToArray();
        var image = new LyLinkFaultImage([new(0x08000101, data)], [], []);
        image.Verify(256, (address, buffer) =>
        {
            Assert.Equal(0x08000100u, address);
            Assert.Equal(20, buffer.Length);
            data.CopyTo(buffer, 1);
        }, () => { });
        Assert.Throws<InvalidDataException>(() => image.Verify(256, (_, _) => { }, () => { }));
        var outside = new LyLinkFaultImage([new(0x0807fff0, data)], [], []);
        Assert.Throws<InvalidDataException>(() => outside.Verify(512, (_, _) => throw new Exception(), () => { }));
    }

    [Fact]
    public void SourceLocationsStripThumbBitRespectSequenceBoundsAndPreserveSignedLines()
    {
        byte[] header = [1, 1, 1, 251, 14, 13, 0, 1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 1, 0, .. "sensor.c"u8.ToArray(), 0, 0, 0, 0, 0];
        byte[] program =
        [
            0, 5, 2, 0, 0, 0, 8, // set_address 0x08000000
            3, 9, 1, 2, 4, 3, 126, 1, 2, 4, // lines 10, 8
            0, 1, 1
        ];
        byte[] unit = [4, 0, .. BitConverter.GetBytes(header.Length), .. header, .. program];
        byte[] bytes = [.. BitConverter.GetBytes(unit.Length), .. unit, 0, 0, 0];
        var rows = LyLinkDwarf.FaultLines(bytes, [], []);
        Assert.Equal(2, rows.Count);
        var image = new LyLinkFaultImage([new(0x08000000, new byte[16])], [new(0x08000000, 0x08000008, "read")], rows);
        Assert.Equal("read  ·  sensor.c:10", image.Resolve(0x08000003));
        Assert.Equal("read  ·  sensor.c:8", image.Resolve(0x08000005));
        Assert.Equal("", image.Resolve(0x08000008));
        Assert.Empty(LyLinkDwarf.FaultLines(bytes.AsSpan(0, 11), [], []));
    }

    [Fact]
    public void Dwarf5ReadsLineStringTableAndRejectsInvalidOffsets()
    {
        byte[] header =
        [
            1, 1, 1, 251, 14, 13, 0, 1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 1,
            0, 0, // no directory entries
            1, 1, 31, 2, // one DW_LNCT_path column, DW_FORM_line_strp, two files
            0, 0, 0, 0, 7, 0, 0, 0
        ];
        byte[] lines = [.. "main.c"u8.ToArray(), 0, .. "task.c"u8.ToArray(), 0];
        byte[] program = [0, 5, 2, 0, 0, 0, 8, 3, 40, 1, 2, 4, 0, 1, 1];
        byte[] unit = [5, 0, 4, 0, .. BitConverter.GetBytes(header.Length), .. header, .. program];
        byte[] bytes = [.. BitConverter.GetBytes(unit.Length), .. unit];
        var row = Assert.Single(LyLinkDwarf.FaultLines(bytes, lines, []));
        Assert.Equal("task.c", row.Name);
        Assert.Equal(41, row.Line);
        Assert.Empty(LyLinkDwarf.FaultLines(bytes, lines.AsSpan(0, 7), []));
        Assert.Empty(LyLinkDwarf.FaultLines([1, 2, 3], [], []));
    }

    [Fact]
    public void GuardCanCancelDuringImageComparisonBeforeAnyFurtherRead()
    {
        var image = new LyLinkFaultImage([new(0x08000000, new byte[0x9000])], [], []);
        int guards = 0, reads = 0;
        Assert.Throws<IOException>(() => image.Verify(512, (_, _) => reads++,
            () => { if (++guards == 2) throw new IOException(); }));
        Assert.Equal(1, reads);
    }
}
