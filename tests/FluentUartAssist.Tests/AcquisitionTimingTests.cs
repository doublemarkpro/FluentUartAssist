using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class AcquisitionTimingTests
{
    private static readonly SampleProfile Standard = SampleProfile.Options[0];
    private static readonly LogicPin[] Pins = [new(0, LogicCondition.Rising), new(1)];

    [Fact]
    public void OneMinuteIsAvailableInBothModesAt500kHzWithoutSwitchingModes()
    {
        var timing = new AcquisitionTiming();
        timing.ChangeRate(500_000);
        timing.Duration = timing.Choices().Single(c => c.Label == "1 min").Value;
        Assert.Equal(AcquisitionMode.Buffer, timing.Mode);
        Assert.Equal(30_000_000, timing.Buffer.Depth);
        Assert.Contains(timing.Choices(), c => c.Label == "10 ms");
        Assert.DoesNotContain(timing.Choices(), c => c.Label == "不限");

        timing.SelectMode(AcquisitionMode.Stream, Standard);
        Assert.Equal(500_000, timing.Rate);
        Assert.Equal(60, timing.Choices().Single(c => c.Label == "1 min").Value);
        Assert.Equal(30_000_000, timing.TargetSamples(double.NaN));
        Assert.DoesNotContain(timing.Choices(), c => c.Label == "10 ms");
        timing.Duration = RecordingPlan.Reference;
        timing.ChangeRate(1_000_000);
        Assert.Equal(RecordingPlan.ReferenceDepth, timing.TargetSamples(double.NaN));

        timing.SelectMode(AcquisitionMode.Buffer, Standard);
        Assert.Equal(500_000, timing.Rate);
        Assert.Equal(30_000_000, timing.Duration);
        timing.Duration = timing.Choices().Single(c => c.Label == "10 ms").Value;
        timing.SelectMode(AcquisitionMode.Stream, Standard);
        Assert.Equal(1_000_000, timing.Rate);
        Assert.Equal(RecordingPlan.Reference, timing.Duration);
        Assert.Equal(5000, timing.Buffer.Depth);
    }

    [Theory]
    [InlineData(false, false, 3, true, null)]
    [InlineData(false, true, 0, false, null)]
    [InlineData(true, false, 0, false, 60_000_000L)]
    [InlineData(true, true, 0, false, 60_000_000L)]
    public void OnlyBufferStartUsesTriggerAndRepeat(bool stream, bool immediate, int repeats, bool triggered, long? target)
    {
        var timing = new AcquisitionTiming();
        if (stream) timing.SelectMode(AcquisitionMode.Stream, Standard);
        var settings = timing.CreateSampling(Pins, immediate, 3, 25, true, 1.2, double.NaN);
        settings.Validate();
        Assert.Equal(repeats, settings.Repeat);
        Assert.Equal(triggered, settings.Triggered);
        Assert.Equal(target, settings.RecordingSamples);
        Assert.Equal(stream ? RecordingPlan.SegmentDepth(timing.Rate) : timing.Buffer.Depth, settings.Depth);
        Assert.Equal(LogicCondition.Rising, Pins[0].Condition);
    }

    [Fact]
    public void CustomAndOpenEndedTargetsDoNotAffectBuffer()
    {
        var timing = new AcquisitionTiming();
        timing.SelectDepth(16384);
        timing.SelectMode(AcquisitionMode.Stream, Standard);
        timing.Duration = 0;
        Assert.Equal(0, timing.TargetSamples(double.NaN));
        timing.Duration = RecordingPlan.Custom;
        Assert.Equal(7_200_000_000, timing.TargetSamples(7200));
        Assert.Throws<ArgumentException>(() => timing.TargetSamples(double.NaN));
        timing.SelectMode(AcquisitionMode.Buffer, Standard);
        timing.ChangeRate(20_000_000);
        var start = timing.CreateSampling(Pins, false, 1, 20, false, 1, double.NaN);
        start.Validate();
        Assert.Null(start.Recording);
        Assert.Equal(16384, start.Depth);
    }

    [Fact]
    public void SwitchingBackRespectsChannelLimitsAndKeepsBufferDuration()
    {
        var timing = new AcquisitionTiming();
        timing.ChangeRate(100_000_000);
        timing.Duration = 1_000_000;
        timing.SelectMode(AcquisitionMode.Stream, SampleProfile.Options[^1]);
        timing.ChangeRate(50_000_000);
        timing.SelectMode(AcquisitionMode.Buffer, Standard);
        Assert.Equal(Standard.Maximum, timing.Rate);
        Assert.Equal(200_000, timing.Buffer.Depth);
        timing.SelectMode(AcquisitionMode.Stream, Standard);
        Assert.Equal(Standard.Maximum, timing.Rate);
        Assert.Equal(60, timing.StreamSeconds);
    }
}
