using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LyLinkNorTests
{
    [Fact]
    public void SectorMergePreservesBothNeighborsAndSkipsIdenticalData()
    {
        var flash = new LyLinkNor(new LyLinkNorSample().Exchange);
        var part = flash.Identify();
        var original = flash.Read(part, 0, 8192, default);
        byte[] change = [0, 0, 255, 1];
        Assert.Equal(2, flash.Program(part, 4094, change, 0, original, default));
        var expected = original.ToArray();
        change.CopyTo(expected, 4094);
        var after = flash.Read(part, 0, 8192, default);
        Assert.Equal(expected, after);
        Assert.Equal(0, flash.Program(part, 4094, change, 0, after, default));
        Assert.Throws<IOException>(() => flash.Program(part, 4094, change, 0, original, default));
        Assert.Throws<InvalidDataException>(() => flash.Program(part, 4094, change, 0, original[..4096], default));
        Assert.Throws<InvalidDataException>(() => flash.Read(part, int.MaxValue, 2, default));
        Assert.Equal(after, flash.Read(part, 0, 8192, default));
    }

    [Fact]
    public void CancelDuringEraseFinishesOnlyCurrentSector()
    {
        var chip = new LyLinkNorSample();
        using var stop = new CancellationTokenSource();
        var flash = new LyLinkNor(cmd => { if (cmd[0] == 0x20) stop.Cancel(); return chip.Exchange(cmd); });
        var part = flash.Identify();
        var old = flash.Read(part, 0, 8192, default);
        Assert.Throws<OperationCanceledException>(() => flash.Program(part, 4095, [0, 0], 0, old, stop.Token));
        old[4095] = 0;
        Assert.Equal(old, flash.Read(part, 0, 8192, default));
    }

    [Fact]
    public void UnknownChipAndTruncatedExchangesFailClosed()
    {
        Assert.Throws<NotSupportedException>(() => new LyLinkNor(_ => [0, 0xEF, 0x40, 0x19]).Identify());
        Assert.Throws<IOException>(() => new LyLinkNor(_ => [0]).Identify());
        var chip = new LyLinkNorSample();
        var flash = new LyLinkNor(cmd => cmd[0] == 0x05 ? [0, 4] : chip.Exchange(cmd));
        var part = flash.Identify();
        Assert.Throws<IOException>(() => flash.Program(part, 0, [1], 0, flash.Read(part, 0, 4096, default), default));
        Assert.Throws<IOException>(() => LyLinkNor.Compare(1, [1], [2]));
    }
}
