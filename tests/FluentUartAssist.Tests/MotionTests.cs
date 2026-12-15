using FluentUartAssist.Core;
using Xunit;
namespace FluentUartAssist.Tests;

public sealed class MotionTests
{
    [Fact]
    public void SignalsAreDeterministicAndHoldLeavesWrittenValuesAlone()
    {
        var bank = new SlaveStations(SlaveProfile.Example());
        var wave = new SlaveSignal(2, 10, SignalShape.Sine, 0, 100, 1000, 2, 0, "", []);
        bank.SetSignal(1, wave);
        bank.SetSignal(1, wave with { Address = 11, Shape = SignalShape.Counter, Period = 100 });
        bank.SetSignal(1, wave with { Address = 12, Shape = SignalShape.Formula, Source = 11, Expression = "x * 3", Period = 100 });
        bank.SetSignal(1, wave with { Address = 13, Shape = SignalShape.Replay, Samples = SlaveSignal.ReadSamples("t,v\n1,8\n2,15"), Period = 200 });
        bank.Advance(250);
        Assert.Equal(new ushort[] { 100, 4, 12, 15 }, bank.Read(1, 2, 10, 4));
        bank.Advance(750);
        Assert.Equal(0, bank.Read(1, 2, 10, 1)[0]);
        bank.SetSignal(1, wave with { Shape = SignalShape.Hold });
        bank.Edit(1, 2, 10, [123]);
        bank.Advance(1250);
        Assert.Equal(123, bank.Read(1, 2, 10, 1)[0]);
        Assert.Equal(0, bank.Read(2, 2, 10, 1)[0]);
    }

    [Fact]
    public void OfflineAndBadChecksumsOnlyApplyToDesignatedRequests()
    {
        var profile = SlaveProfile.Example();
        profile.Stations[0] = profile.Stations[0] with { DropEvery = 3, CorruptEvery = 2 };
        var bank = new SlaveStations(profile);
        byte[] cmd = [1, 3, 0, 0, 0, 1];
        Assert.False(bank.Process(cmd, true).Corrupt);
        Assert.True(bank.Process(cmd, true).Corrupt);
        Assert.True(bank.Process(cmd, true).Silent);
        Assert.False(bank.Process(cmd, false).Corrupt);
    }
}
