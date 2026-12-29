using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LogicPreferenceTests
{
    [Fact]
    public void SamplingNamesFollowPhysicalPinsAcrossRestartsEvenWhenDisabled()
    {
        var path = Path.GetTempFileName();
        try
        {
            // A profile change can temporarily remove a named pin from the active set.
            var settings = new SamplingSettings(3, new AcquisitionTiming().Settings(), [new(7)],
                1, 0, 1, false, 2, 25, false);
            LocalFiles.Save(path, new Preferences
            {
                Sampling = settings,
                SamplingNames = new() { [7] = "模块 TX", [2] = "唤醒", [15] = "复位" }
            });
            var saved = Preferences.Load(path);
            Assert.Equal(7, Assert.Single(saved.Sampling!.Pins).Id);
            Assert.Equal("模块 TX", saved.SamplingNames![7]);
            Assert.Equal("复位", saved.SamplingNames[15]);
            saved.SamplingNames.Remove(7);
            LocalFiles.Save(path, saved);
            var restored = Preferences.Load(path).SamplingNames!;
            Assert.False(restored.ContainsKey(7));
            Assert.Equal("唤醒", restored[2]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void InvalidSamplingNamesDoNotDiscardOtherPreferences()
    {
        var path = Path.GetTempFileName();
        try
        {
            LocalFiles.Save(path, new Preferences
            {
                SessionName = "测试",
                SamplingNames = new()
                {
                    [-1] = "负数", [0] = "RX", [1] = " ", [2] = "a\nb", [3] = new string('a', 65),
                    [4] = null!, [16] = "越界"
                }
            });
            var saved = Preferences.Load(path);
            Assert.Equal("测试", saved.SessionName);
            Assert.Equal("RX", Assert.Single(saved.SamplingNames!).Value);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ModeSwitchKeepsIndependentDepthRateAndDurationAfterRestart()
    {
        var profile = SampleProfile.Options[^1];
        var timer = new AcquisitionTiming();
        timer.ChangeRate(5_000_000);
        timer.SelectDepth(16384);
        timer.SelectMode(AcquisitionMode.Stream, profile);
        timer.ChangeRate(100_000_000);
        timer.Duration = 120;
        var settings = new SamplingSettings(3, timer.Settings(), [new(0), new(7, LogicCondition.Rising)],
            5.5, 2, 1.7, true, 9, 44, true);
        var path = Path.GetTempFileName();
        try
        {
            LocalFiles.Save(path, new Preferences { Sampling = settings });
            var saved = Preferences.Load(path).Sampling!;
            Assert.Equal(profile, saved.ValidProfile());
            Assert.Equal(settings.Pins, saved.Pins);
            Assert.Equal(settings with { Pins = saved.Pins }, saved);
            var restored = AcquisitionTiming.Restore(saved.Timing, profile);
            Assert.True(restored.Streaming);
            Assert.Equal(120, restored.Duration);
            Assert.Equal(100_000_000, restored.Rate);
            restored.SelectMode(AcquisitionMode.Buffer, profile);
            Assert.Equal(new SampleTiming(5_000_000, 16384), restored.Buffer);
            restored.SelectMode(AcquisitionMode.Stream, profile);
            Assert.Equal(timer.Settings(), restored.Settings());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void InvalidOptionsFallBackAndReferenceKeepsTheCustomTime()
    {
        var profile = SampleProfile.Options[0];
        var timer = new AcquisitionTiming();
        timer.SelectMode(AcquisitionMode.Stream, profile);
        timer.Duration = RecordingPlan.Custom;
        timer.FixedReference = true;
        var restored = AcquisitionTiming.Restore(timer.Settings(), profile);
        Assert.Equal(RecordingPlan.ReferenceDepth, restored.TargetSamples(12));
        restored.FixedReference = false;
        Assert.Equal(12_000_000, restored.TargetSamples(12));
        Assert.False(AcquisitionTiming.Restore(timer.Settings() with { StreamRate = -1 }, profile).Streaming);
        var invalid = new SamplingSettings(16, timer.Settings(), [new(2), new(2)], 1, 0, 1, false, 2, 25, false);
        Assert.Null(invalid.ValidProfile());
        Assert.Null((invalid with { Pins = [new(19)] }).ValidProfile());
    }

    [Fact]
    public void RememberDecoderParametersWithoutSavingCapturedDataOrPrivateRules()
    {
        var cap = new LogicCapture(5_000_000, 10000, [new(0, "CLK", true, []), new(3,"RX", true, [])], []);
        var spec = new FrameSpec { Name = "excluded-rule" };
        var plan = new LogicPlan([new(LogicKind.Uart, 3, Baud: 57600, Invert: true, Parity: 2, Stops: 2,
            TextEncoding: LogicEncoding.Gbk), new(LogicKind.Uart, 0), new(LogicKind.Spi, 0, 3)],
            spec, 0, 3, 600, 2.75, false, true);
        var report = new LogicReport(cap, plan, [new("UART", 0, [new(1, 2, 23)], "excluded-row")]);
        var json = JsonSerializer.Serialize(DecoderSettings.From(report, null));
        Assert.DoesNotContain("excluded-", json);
        var saved = JsonSerializer.Deserialize<DecoderSettings>(json)!;
        Assert.True(saved.SessionRule);
        var next = saved.Prepare(cap, saved.Compatible(cap), spec);
        Assert.True(next.Pending);
        Assert.Empty(next.Frames);
        Assert.Equal(plan.Buses, next.Plan.Buses);
        Assert.Equal(plan with { Buses = next.Plan.Buses }, next.Plan);
        var reduced = cap with { Channels = [cap.Channel(3)] };
        var partial = saved.Prepare(reduced, saved.Compatible(reduced), null);
        Assert.Equal(plan.Buses[0], Assert.Single(partial.Plan.Buses));
        Assert.Null(partial.Plan.Protocol);
        Assert.Equal((-1, -1), (partial.Plan.Tx, partial.Plan.Rx));
        Assert.False(partial.Plan.Mixed);
        Assert.Empty(saved.Compatible(reduced with { Rate = 100000 }));
        var local = DecoderSettings.From(report, "demo.fuaprotocol");
        Assert.False(local.SessionRule);
        Assert.Equal("demo.fuaprotocol", local.ProtocolFile);
    }
}
