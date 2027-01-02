using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkPinTests
{
    [Fact]
    public void GpioCommandsUsePinIndicesAndLittleEndianWidths()
    {
        List<byte[]> calls = [];
        var pins = new LyLinkPinSession(new(packet => { calls.Add(packet); return [0x80, 0, 0xfa]; }));
        pins.ReadLevels();
        Assert.Equal((byte)10, pins.Levels);
        Assert.False(pins.Claimed);
        pins.Configure(3, LyLinkGpioMode.OpenDrainHigh);
        Assert.Equal(LyLinkGpioMode.OpenDrainHigh, pins.Mode(3));
        pins.Pulse(2, false, 1000);
        pins.Pulse(1, true, 1);
        Assert.True(pins.Claimed);
        pins.Restore();
        Assert.Null(pins.Mode(3));
        Assert.Null(pins.Levels);
        Assert.False(pins.Claimed);
        Assert.Equal(new byte[] { 0x80, 0x48, 0 }, calls[0]);
        Assert.Equal(new byte[] { 0x80, 0x48, 1, 3, 6 }, calls[1]);
        Assert.Equal(new byte[] { 0x80, 0x48, 2, 2, 0, 0xe8, 3 }, calls[2]);
        Assert.Equal(new byte[] { 0x80, 0x48, 2, 1, 1, 1, 0 }, calls[3]);
        Assert.Equal(new byte[] { 0x80, 0x48, 3 }, calls[4]);
    }

    [Fact]
    public void InvalidParametersNeverClaimOrSend()
    {
        int calls = 0;
        var pins = new LyLinkPinSession(new(_ => { calls++; return []; }));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.Configure(4, LyLinkGpioMode.Floating));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.Configure(1, (LyLinkGpioMode)7));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.Pulse(2, true, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.Pulse(0, true, 1001));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.StartPwm(0, 9, 500));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.StartPwm(0, 10_000_001, 500));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.StartPwm(0, 50, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.StartPwm(0, 50, 1001));
        Assert.Throws<ArgumentOutOfRangeException>(() => pins.Measure(-1));
        Assert.False(pins.Claimed);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(1000, 50)]
    [InlineData(1500, 75)]
    [InlineData(1511, 76)]
    [InlineData(2000, 100)]
    public void ServoRoundsToHardwareDuty(int us, int expected)
    {
        Assert.Equal(expected, LyLinkPinSession.ServoDuty(us));
        Assert.Throws<ArgumentOutOfRangeException>(() => LyLinkPinSession.ServoDuty(999));
        Assert.Throws<ArgumentOutOfRangeException>(() => LyLinkPinSession.ServoDuty(2001));
    }

    [Fact]
    public void ChannelsKeepSeparateSettingsAndRestoreAfterLastStop()
    {
        List<byte[]> calls = [];
        var pins = new LyLinkPinSession(new(packet =>
        {
            calls.Add(packet);
            return [0x80, 0, 0, 0, 0xf3, 3, 0, 0];
        }));
        pins.StartPwm(0, 10, 0);
        pins.StartPwm(3, 10_000_000, 1000);
        Assert.Equal(new byte[] { 0x80, 0x49, 0, 1, 10, 0, 0, 0, 0, 0 }, calls[0]);
        Assert.Equal(new byte[] { 0x80, 0x49, 3, 1, 0x80, 0x96, 0x98, 0, 0xe8, 3 }, calls[1]);
        Assert.Equal(new LyLinkPwmOutput(10, 0, 1011), pins.Output(0));
        Assert.Throws<InvalidOperationException>(() => pins.Measure(1));
        pins.StopPwm(0);
        Assert.Null(pins.Output(0));
        Assert.NotNull(pins.Output(3));
        Assert.Equal(3, calls.Count);
        Assert.Equal(new byte[] { 0x80, 0x49, 0, 0, 10, 0, 0, 0, 0, 0 }, calls[2]);
        pins.StopPwm(3);
        Assert.False(pins.Claimed);
        Assert.Equal(5, calls.Count);
        Assert.Equal(new byte[] { 0x80, 0x48, 3 }, calls[4]);
    }

    [Fact]
    public void MeasurementDecodesFractionalHzDutyAndMicrosecondsThenRestores()
    {
        List<byte[]> calls = [];
        var pins = new LyLinkPinSession(new(packet =>
        {
            calls.Add(packet);
            return [0x80, 0, 1, 0, 0x11, 0x27, 0, 0, 0xf4, 1, 0xf4, 1, 0, 0, 0xe8, 3, 0, 0];
        }));
        Assert.Equal(new LyLinkPwmSignal(true, false, 1000.1, 500, 500, 1000), pins.Measure(2));
        Assert.Equal(new byte[] { 0x80, 0x4c, 2, 80, 0 }, calls[0]);
        Assert.Equal(new byte[] { 0x80, 0x48, 3 }, calls[1]);
        Assert.False(pins.Claimed);
        Assert.Equal(new LyLinkPwmSignal(false, true, 0, 0, 0, 0),
            new LyLinkClient(_ => [0x80, 0, 0, 1]).MeasurePinPwm(0));
        Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => [0x80, 0, 1, 1]).MeasurePinPwm(2));
        Assert.Throws<InvalidDataException>(() => new LyLinkClient(_ => [0x80, 0, 1, 1, 0, 0, 0, 0, 0xff, 0xff,
            0, 0, 0, 0, 0, 0, 0, 0]).MeasurePinPwm(2));
    }

    [Fact]
    public void MissingAcknowledgementReservesChannelWithoutReplayingItsStart()
    {
        List<byte[]> calls = [];
        var pins = new LyLinkPinSession(new(packet =>
        {
            calls.Add(packet);
            if (calls.Count == 1) throw new TimeoutException();
            return [0x80, 0];
        }));
        Assert.Throws<TimeoutException>(() => pins.StartPwm(2, 1000, 250));
        Assert.True(pins.Uncertain);
        Assert.True(pins.Claimed);
        Assert.Throws<InvalidOperationException>(() => pins.StartPwm(2, 2000, 250));
        Assert.Single(calls);
        pins.Restore();
        Assert.Equal(3, calls.Count);
        Assert.Equal(new byte[] { 0x80, 0x49, 2, 0, 0xe8, 3, 0, 0, 0xf4, 1 }, calls[1]);
        Assert.False(pins.Claimed);
        Assert.False(pins.Uncertain);
    }

    [Fact]
    public void CleanupAttemptsEveryStopAndRetainsOnlyUnconfirmedChannels()
    {
        List<byte[]> calls = [];
        var pins = new LyLinkPinSession(new(packet =>
        {
            calls.Add(packet);
            if (calls.Count == 3) return [0x80, 0xfe];
            return [0x80, 0, 0, 0, 50, 0, 0, 0];
        }));
        pins.StartPwm(1, 50, 50);
        pins.StartPwm(3, 50, 100);
        Assert.Throws<IOException>(pins.Restore);
        Assert.Equal(5, calls.Count);
        Assert.Null(pins.Output(3));
        Assert.NotNull(pins.Output(1));
        Assert.True(pins.Uncertain);
        pins.Restore();
        Assert.Equal(7, calls.Count);
        Assert.Equal(1, calls[5][2]);
        Assert.False(pins.Claimed);
    }

    [Fact]
    public void ExplicitRefusalDoesNotRetainNewPins()
    {
        var pins = new LyLinkPinSession(new(_ => [0x80, 0xfe]));
        Assert.Throws<InvalidOperationException>(() => pins.Configure(1, LyLinkGpioMode.PushPullHigh));
        Assert.False(pins.Claimed);
        Assert.False(pins.Uncertain);
        pins = new LyLinkPinSession(new(_ => [0x80, 1]));
        Assert.Throws<NotSupportedException>(() => pins.StartPwm(1, 50, 75));
        Assert.False(pins.Claimed);
    }

    [Fact]
    public void DemoHasBothPeriodicAndStaticInputs()
    {
        var demo = new LyLinkPinSession();
        demo.ReadLevels();
        Assert.Equal((byte)5, demo.Levels);
        demo.Configure(1, LyLinkGpioMode.PullUp);
        demo.Configure(2, LyLinkGpioMode.OpenDrainLow);
        Assert.Equal((byte)3, demo.Levels);
        demo.Restore();
        Assert.Equal(1000, demo.Measure(0).FrequencyHz);
        Assert.Equal(1500u, demo.Measure(1).HighMicroseconds);
        Assert.True(demo.Measure(2).High);
        Assert.False(demo.Measure(3).High);
        Assert.False(demo.Measure(3).HasSignal);
    }
}
