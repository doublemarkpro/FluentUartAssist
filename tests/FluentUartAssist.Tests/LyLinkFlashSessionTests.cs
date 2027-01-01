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

    private sealed class ReadOnlyFlash(byte[] bytes) : ILyLinkFlashTarget
    {
        public List<(int Address, int Count)> Reads { get; } = [];
        public string Identify() => "read-only";
        public void Read(int address, Span<byte> buffer, CancellationToken token)
        {
            Assert.Equal(0, (address | buffer.Length) & 3);
            Assert.InRange(buffer.Length, 4, 1024);
            Reads.Add((address, buffer.Length));
            bytes.AsSpan(address - Base, buffer.Length).CopyTo(buffer);
        }
        public void Begin() => throw new NotSupportedException();
        public void Erase(LyLinkFlashSector sector) => throw new NotSupportedException();
        public void Program(int address, byte[] data, CancellationToken token) => throw new NotSupportedException();
        public void Finish() => throw new NotSupportedException();
        public void CheckProtection(IReadOnlyList<LyLinkFlashSector> sectors) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Theory]
    [InlineData(LyLinkFlashChip.STM32F103RC)]
    [InlineData(LyLinkFlashChip.STM32F407VE)]
    public void ReadOnlyVerifySkipsGapsAndCountsActualImageBytesAcrossSectors(LyLinkFlashChip chip)
    {
        byte[] data = new byte[LyLinkFlashPlan.CapacityOf(chip)];
        new Random(235).NextBytes(data);
        var image = new LyLinkFlashImage("sparse.hex", "test", [
            new(Base + 3, data[3..5]),
            new(Base + 65535, data[65535..69000]),
            new(Base + data.Length - 1, data[^1..])
        ]);
        var plan = image.Plan(chip);
        var target = new ReadOnlyFlash(data);
        var progress = new List<LyLinkFlashProgress>();
        using var job = new LyLinkFlashSession(plan, target, true);
        job.Run(default, progress.Add);
        Assert.Equal((Base, 8), target.Reads[0]);
        Assert.Equal((Base + data.Length - 4, 4), target.Reads[^1]);
        Assert.Equal(8 + (69000 - 65532) + 4, target.Reads.Sum(r => r.Count));
        Assert.Equal(plan.DataBytes, progress[^1].VerifiedBytes);
        Assert.Equal(Base + data.Length - 1, progress[^1].Address);
        Assert.All(progress.SkipLast(1), p =>
        {
            Assert.Equal(LyLinkFlashPhase.Verify, p.Phase);
            Assert.Equal(p.VerifiedBytes * 100 / plan.DataBytes, p.Percent);
            Assert.True(p.Percent < 100);
        });
        Assert.Equal(100, progress[^1].Percent);
    }

    [Fact]
    public void CancellingReadOnlyVerifyBeforeSecondChunkStopsAtFirstRead()
    {
        var target = new ReadOnlyFlash(new byte[4096]);
        var plan = new LyLinkFlashImage("app.bin", "test", [new(Base, new byte[4096])]).Plan(LyLinkFlashChip.STM32F407VE);
        using var cancel = new CancellationTokenSource();
        using var job = new LyLinkFlashSession(plan, target, true);
        Assert.Throws<OperationCanceledException>(() => job.Run(cancel.Token, p =>
        {
            if (p.VerifiedBytes == 1024) cancel.Cancel();
        }));
        Assert.Single(target.Reads);
        Assert.False(job.EraseRequested || job.HaltRequested);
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
