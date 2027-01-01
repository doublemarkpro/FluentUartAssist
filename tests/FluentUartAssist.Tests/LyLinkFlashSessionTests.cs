using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkFlashSessionTests
{
    private const int Base = LyLinkFlashImage.FlashBase;

    private static LyLinkFlashPlan Plan(LyLinkFlashChip chip) =>
        new LyLinkFlashImage("test.hex", "test", [
            new(Base + 3, [0, 1, 2]),
            new(Base + 128, [0xFF, 0xFF]),
            new(Base + 65534, [8, 7, 6, 5]),
            new(Base + 0x2FFFF, [0x20])
        ]).Plan(chip);

    [Theory]
    [InlineData(LyLinkFlashChip.STM32F103RC)]
    [InlineData(LyLinkFlashChip.STM32F407VE)]
    public void PreservesHolesAndAllUnselectedBytesWithMonotonicProgress(LyLinkFlashChip chip)
    {
        var plan = Plan(chip);
        var memory = new LyLinkSimFlash(chip);
        var expected = memory.Bytes.ToArray();
        foreach (var block in plan.Image.Blocks) block.Data.CopyTo(expected, block.Address - Base);
        var progress = new List<LyLinkFlashProgress>();
        using (var job = LyLinkFlashSession.Simulate(plan, memory, false))
        {
            job.Run(default, progress.Add);
            Assert.Throws<InvalidOperationException>(() => job.Run(default, progress.Add));
        }
        Assert.Equal(expected, memory.Bytes.ToArray());
        Assert.Equal(100, progress[^1].Percent);
        Assert.Equal(plan.EraseBytes, progress[^1].VerifiedBytes);
        Assert.Equal(plan.Sectors.Length, progress.Count(p => p.Phase == LyLinkFlashPhase.Erase));
        Assert.True(progress.Zip(progress.Skip(1)).All(pair => pair.First.Percent <= pair.Second.Percent));
        Assert.Single(progress, p => p.Percent == 100);
        memory.Bytes[7] ^= 1; // A sparse hole is outside verify-only's scope.
        using var check = LyLinkFlashSession.Simulate(plan, memory, true);
        check.Run(default, progress.Add);
        Assert.Equal(plan.DataBytes, progress[^1].VerifiedBytes);
        Assert.False(check.HaltRequested || check.EraseRequested);
    }

    [Fact]
    public void MismatchReportsFirstAddressAndNeverAltersTheDevice()
    {
        var plan = Plan(LyLinkFlashChip.STM32F103RC);
        var memory = new LyLinkSimFlash(plan.Chip);
        var before = memory.Bytes.ToArray();
        using var check = LyLinkFlashSession.Simulate(plan, memory, true);
        var ex = Assert.Throws<InvalidDataException>(() => check.Run(default, _ => { }));
        Assert.Contains("0x08000003", ex.Message);
        Assert.Equal(before, memory.Bytes.ToArray());
    }

    [Fact]
    public void CorruptPreservedByteAbortsBeforeLaterSectors()
    {
        var plan = Plan(LyLinkFlashChip.STM32F407VE);
        var memory = new LyLinkSimFlash(plan.Chip);
        int erases = 0;
        using var job = LyLinkFlashSession.Simulate(plan, memory, false);
        var ex = Assert.Throws<InvalidDataException>(() => job.Run(default, p =>
        {
            if (p.Phase == LyLinkFlashPhase.Erase) erases++;
            if (p.Phase == LyLinkFlashPhase.Verify && p.Address == Base) memory.Bytes[20] ^= 1;
            Assert.NotEqual(100, p.Percent);
        }));
        Assert.Contains("0x08000014", ex.Message);
        Assert.Equal(1, erases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationPreventsLaterWritesAndAllowsAFreshSession(bool afterErase)
    {
        var plan = Plan(LyLinkFlashChip.STM32F103RC);
        var memory = new LyLinkSimFlash(plan.Chip);
        var before = memory.Bytes.ToArray();
        using var cancel = new CancellationTokenSource();
        using (var job = LyLinkFlashSession.Simulate(plan, memory, false))
        {
            Assert.Throws<OperationCanceledException>(() => job.Run(cancel.Token, p =>
            {
                if (p.Phase == (afterErase ? LyLinkFlashPhase.Program : LyLinkFlashPhase.Erase)) cancel.Cancel();
            }));
            Assert.Equal(afterErase, job.EraseRequested);
        }
        int preserved = afterErase ? plan.Sectors[0].Size : 0;
        Assert.True(memory.Bytes[preserved..].SequenceEqual(before.AsSpan(preserved)));
        if (afterErase)
        {
            Assert.Equal(0, memory.Bytes[3]);
            Assert.Equal(before[7], memory.Bytes[7]);
            Assert.Equal(before[preserved - 1], memory.Bytes[preserved - 1]);
        }
        using var retry = LyLinkFlashSession.Simulate(plan, memory, false);
        retry.Run(default, _ => { });
        Assert.Equal(0, memory.Bytes[3]);
    }

    [Fact]
    public void SessionPinsDataAndRejectsModifiedOrMismatchedSectorPlans()
    {
        var plan = Plan(LyLinkFlashChip.STM32F103RC);
        var memory = new LyLinkSimFlash(plan.Chip);
        Assert.Throws<InvalidOperationException>(() => LyLinkFlashSession.Simulate(plan, new(LyLinkFlashChip.STM32F407VE), false));
        Assert.Throws<InvalidDataException>(() => LyLinkFlashSession.Simulate(plan with { Sectors = plan.Sectors[..1] }, memory, false));
        using var job = LyLinkFlashSession.Simulate(plan, memory, false);
        plan.Image.Blocks[0].Data[0] = 99;
        job.Run(default, _ => { });
        Assert.Equal(0, memory.Bytes[3]);
    }
}
