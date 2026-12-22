using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicPulseTests
{
    private readonly LogicChannel _pwm = new(3, "PWM", false, [5, 255, 1005, 1255, 2005]);

    [Theory]
    [InlineData(5, true)]
    [InlineData(254, true)]
    [InlineData(255, false)]
    [InlineData(2004, false)]
    public void PointerMeasuresOneLocalCycle(int sample, bool high)
    {
        var pulse = LogicPulse.At(_pwm, sample)!.Value;
        Assert.Equal(high, pulse.High);
        Assert.Equal(1000, pulse.Period);
        Assert.Equal(1000, pulse.Frequency(1_000_000));
        Assert.Equal(25, pulse.Duty);
        Assert.Equal(250, pulse.HighWidth);
        Assert.Equal(750, pulse.LowWidth);
        Assert.Equal(75, LogicPulse.At(_pwm, sample, true)!.Value.Duty);
        Assert.Contains("kHz", pulse.Describe(1_000_000));
    }

    [Fact]
    public void MovingAcrossAnEdgeChangesWidthAndKeepsTimeOnlyReadings()
    {
        var pwm = new LogicChannel(1, "", false, [1000, 1859, 9659, 10518]);
        var high = LogicPulse.At(pwm, 1858)!.Value;
        var low = LogicPulse.At(pwm, 1859)!.Value;
        Assert.Equal(859, high.Width);
        Assert.Equal(7800, low.Width);
        Assert.Equal(8659, low.Period);
        Assert.Equal(high.Frequency(100_000_000), low.Frequency(100_000_000));
        Assert.Equal(9.92, Math.Round(low.Duty!.Value, 2));
        string text = low.Describe(100_000_000);
        Assert.Contains(LogicPulse.Duration(8659, 100_000_000), text);
        Assert.Contains(LogicPulse.Duration(859, 100_000_000), text);
        Assert.DoesNotContain("点", text);
        Assert.Contains("无完整周期", LogicPulse.At(pwm with { Edges = [2, 4] }, 3)!.Value.Describe(100_000_000));
    }

    [Fact]
    public void TruncatedAndIsolatedPulsesDoNotInventACycle()
    {
        Assert.Null(LogicPulse.At(_pwm, 4));
        Assert.Null(LogicPulse.At(_pwm, 2005));
        Assert.Null(LogicPulse.At(_pwm with { Edges = [] }, 10));
        var isolated = LogicPulse.At(_pwm with { Edges = [1, 2] }, 1)!.Value;
        Assert.Equal(1, isolated.Width);
        Assert.Null(isolated.Duty);
        Assert.Null(isolated.Frequency(1000));
        Assert.Contains("ns", isolated.Describe(100_000_000));
    }

    [Fact]
    public void UndoRestoresGroupsAndSkipsMotionWithoutChange()
    {
        var history = new MarkerHistory();
        var a = TimeMarkers.Empty.Add(5).Add(10).Add(20);
        var b = a.Move(1, 23);
        history.Remember(a, b);
        history.Remember(b, b.Move(1, 23));
        history.Remember(b, TimeMarkers.Empty);
        Assert.Same(b, history.Undo(TimeMarkers.Empty));
        Assert.Same(a, history.Undo(b));
        Assert.False(history.CanUndo);
        for (int i = 0; i < 80; i++) history.Remember(a, b);
        for (int i = 0; i < 64; i++) Assert.Same(a, history.Undo(b));
        Assert.False(history.CanUndo);
        history.Remember(a,b);
        history.Reset();
        Assert.Same(b, history.Undo(b));
    }
}
