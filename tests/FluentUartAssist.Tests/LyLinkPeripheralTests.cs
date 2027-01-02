using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkPeripheralTests
{
    static readonly LyLinkBusStep Temp = new("温度", 100, "48", 1, "00", 2, "", 0, false, 0, "", "19 80");
    static readonly LyLinkBusStep Spi = new("读取 JEDEC", 1000, "", 0, "", 0, "9F", 0, false, 3, "FF", "00 EF 40 18");

    [Theory]
    [InlineData("48", "90", "91")]
    [InlineData("0x08", "10", "11")]
    [InlineData("77", "EE", "EF")]
    public void AddressIncludesReadAndWriteBit(string address, string write, string read)
    {
        string actual = LyLinkBusAnalysis.AddressPair(address);
        Assert.Equal(LyLinkBusAnalysis.AddressFromByte(read), LyLinkBusAnalysis.AddressFromByte(write));
        Assert.Contains("写  0x" + write, actual);
        Assert.Contains("读  0x" + read, actual);
    }

    [Fact]
    public void CrcCheckValuesAndReservedAddressLimits()
    {
        Assert.Equal(0xf4, LyLinkBusAnalysis.Crc8("123456789"u8));
        Assert.Equal(0x4b37, LyLinkBusAnalysis.Crc16("123456789"u8));
        Assert.Throws<ArgumentException>(() => LyLinkBusAnalysis.AddressPair("00"));
        Assert.Throws<ArgumentException>(() => LyLinkBusAnalysis.AddressPair("78"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SpiCommandPreservesModePaddingAndByteAlignment(int mode)
    {
        var item = Spi with { Mode = mode };
        var group = new LyLinkBusPlan(LyLinkBusPlan.Version, true, 50, [item]);
        var fromFile = LyLinkBusPlan.Parse(group.ToJson(), true);
        Assert.Equal(item, Assert.Single(fromFile.Steps));
        List<LyLinkBusEntry> rx = [];
        await fromFile.RunAsync(new LyLinkBusSimulation().Client, "test", false, rx.Add, default);
        var read = Assert.Single(rx);
        Assert.Equal(3, read.Command.Padding);
        Assert.Equal("9F FF FF FF", read.Command.TxHex);
        Assert.Equal("00 EF 40 18", read.RxHex);
        Assert.Equal(mode, read.Command.Mode);
    }

    [Fact]
    public async Task RegisterStepsAreExactEvenWhenNamesRepeat()
    {
        var group = new LyLinkBusPlan(LyLinkBusPlan.Version, false, 250,
            [Temp, Temp with { Address = "68", Register = "75", Length = 1, Expected = "68" }]);
        List<LyLinkBusEntry> rx = [];
        await LyLinkBusPlan.Parse(group.ToJson(), false).RunAsync(new LyLinkBusSimulation().Client, "test", false, rx.Add, default);
        Assert.Equal(2, rx.Count);
        Assert.Equal("19 80", rx[0].RxHex);
        Assert.Equal("68", rx[1].RxHex);
        Assert.False(LyLinkBusAnalysis.SameTransfer(rx[0], rx[1]));
        Assert.False(LyLinkBusAnalysis.SameTransfer(rx[0], rx[0] with { Source = "other" }));
        Assert.True(LyLinkBusAnalysis.SameTransfer(rx[0], rx[0] with { Time = DateTimeOffset.Now, Rx = [0, 0] }));
        Assert.Equal("00 10", (Temp with { Register = "0010", RegisterFormat = 2 }).Build(false).TxHex);
        Assert.Equal("10 00", (Temp with { Register = "0010", RegisterFormat = 3 }).Build(false).TxHex);
    }

    [Fact]
    public async Task MismatchKeepsResponseAndStopsBeforeNextTransaction()
    {
        var group = new LyLinkBusPlan(LyLinkBusPlan.Version, false, 100, [Temp with { Expected = "00 00" }, Temp]);
        List<LyLinkBusEntry> rx = [];
        int calls = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            group.RunAsync(new LyLinkBusSimulation().Client, "test", true, rx.Add, default, () => calls++));
        Assert.Equal(1, calls);
        Assert.Equal("19 80", Assert.Single(rx).RxHex);
        Assert.Contains("不符", rx[0].Error);
    }

    [Fact]
    public async Task CancelStopsInsidePlanAndNoRepetitionAfterFailure()
    {
        var plan = new LyLinkBusPlan(LyLinkBusPlan.Version, true, 50, [Spi, Spi]);
        using var cancel = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plan.RunAsync(new LyLinkBusSimulation().Client, "test", true, _ => cancel.Cancel(), cancel.Token, () => calls++));
        Assert.Equal(1, calls);
        List<LyLinkBusEntry> rx = [];
        await Assert.ThrowsAsync<TimeoutException>(() =>
            plan.RunAsync(new LyLinkClient(_ => throw new TimeoutException()), "test", true, rx.Add, default));
        Assert.NotEmpty(Assert.Single(rx).Error);
    }

    [Fact]
    public void BadPlansAreRejectedBeforeAnyTraffic()
    {
        var valid = new LyLinkBusPlan(LyLinkBusPlan.Version, true, 50, [Spi]);
        Assert.Throws<InvalidDataException>(() => LyLinkBusPlan.Parse(valid.ToJson(), false));
        Assert.Throws<ArgumentException>(() => Temp.Build(true));
        Assert.Throws<ArgumentException>(() => (Spi with { Expected = "ABC" }).Build(true));
        Assert.Throws<ArgumentException>(() => (Spi with { Expected = "00 00" }).Build(true));
        Assert.Throws<InvalidDataException>(() => (valid with { Steps = new LyLinkBusStep[33] }).ToJson());
        Assert.Throws<InvalidDataException>(() => (valid with { DelayMs = 49 }).ToJson());
        Assert.Throws<InvalidDataException>(() => (valid with { Steps = [] }).ToJson());
        Assert.Throws<ArgumentException>(() => (Temp with { Tx = "01" }).Build(false));
        Assert.Throws<ArgumentException>(() => (Temp with { RegisterFormat = 4 }).Build(false));
    }

    [Fact]
    public void DigitalReadingsExposeOnlyObservedTransitionsAndBoundedHistory()
    {
        var readings = new LyLinkPinReadings();
        DateTimeOffset start = DateTimeOffset.Now;
        readings.Add(new(start, 1, null));
        readings.Add(new(start.AddMilliseconds(200), 5, null));
        Assert.Null(readings.LastChange(0));
        Assert.Equal(start.AddMilliseconds(200), readings.LastChange(2));
        Assert.Equal(new double?[] { 0d, 1d }, readings.Values(2));
        for (int i = 0; i < 120; i++) readings.Add(new(start.AddSeconds(i + 1), 5, null));
        Assert.Null(readings.LastChange(2));
        Assert.Equal(120, readings.Points.Count);
        Assert.Equal(122, readings.Total);
    }

    [Fact]
    public void MissingPwmSignalNeverCountsAsZeroHertz()
    {
        var readings = new LyLinkPinReadings();
        var pins = new LyLinkPinSession();
        readings.Add(new(DateTimeOffset.Now, null, pins.Measure(0)));
        readings.Add(new(DateTimeOffset.Now, null, pins.Measure(2)));
        Assert.Equal(new double?[] { 1000d, null }, readings.Values(0));
        Assert.Throws<ArgumentException>(() => readings.Add(new(DateTimeOffset.Now, 0, null)));
    }

    [Fact]
    public void WiderServoRangeAlwaysRequiresExplicitConfiguration()
    {
        var range = new LyLinkServoRange(500, 2500);
        Assert.Equal(1500, range.Center);
        Assert.Equal(25, range.Duty(500));
        Assert.Equal(125, range.Duty(2500));
        Assert.Throws<ArgumentException>(() => new LyLinkServoRange().Duty(500));
        Assert.Throws<ArgumentException>(() => new LyLinkServoRange(1780, 1220).Duty(1500));
        Assert.Throws<ArgumentException>(() => new LyLinkServoRange(1001, 2000).Duty(1500));
        Assert.Throws<ArgumentException>(() => range.Duty(1501));
    }

    static readonly LyLinkTargetInfo Target = new("STM32F407VE", 0x2ba01477, 0x410fc241, 0x20000000, 128 * 1024);

    [Fact]
    public void AddressComparisonOnlyUsesCommonBytesOfSameBoard()
    {
        var a = new LyLinkMemory(Target with { RamSize = 8 }, "a", "board", [1, 1, 1, 1, 1, 0, 2, 0]);
        var b = new LyLinkMemory(Target with { RamStart = Target.RamStart + 4, RamSize = 8 }, "a", "board", [1, 0, 1, 0, 0, 0, 0, 0]);
        Assert.Equal(new[] { Target.RamStart + 6 }, b.Differences(a));
        Assert.Throws<InvalidOperationException>(() => a.Differences(new LyLinkMemoryDemo().Read()));
        Assert.Throws<ArgumentException>(() => b.Differences(new(Target with { RamStart = Target.RamStart + 16, RamSize = 4 }, "a", "board", new byte[4])));
    }

    [Fact]
    public void EditsKeepThePageTimestampAndOtherByteReadTimes()
    {
        var before = new LyLinkMemory(Target with { RamSize = 8 }, "a", "board", new byte[8], time: DateTimeOffset.UnixEpoch);
        var after = before.Replace(before.Prepare(before.Start, "01 02", LyLinkMemoryType.Hex));
        Assert.Equal(before.Time, after.Time);
        Assert.Equal(before.Time, after.ReadAt(before.Start + 2));
        Assert.True(after.ReadAt(before.Start) > before.Time);
        Assert.Equal(after.ReadAt(before.Start), after.ReadAt(before.Start + 1));
        Assert.Equal(new[] { before.Start, before.Start + 1 }, after.Differences(before));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FaultFileRecalculatesFrameAndMatchesOnlyOriginalCode(bool divide)
    {
        var snapshot = LyLinkFaultSnapshot.Example(divide);
        var image = new LyLinkFaultImage([new(0x08000000, [1, 2, 3])], [], []);
        var record = LyLinkFaultRecord.Create("示例", Target, true, snapshot, image);
        var offline = LyLinkFaultRecord.Parse(record.ToJson());
        Assert.True(offline.MatchesCode(image));
        Assert.False(offline.MatchesCode(new([new(0x08000000, [1, 9, 3])], [], [])));
        Assert.False(offline.MatchesCode(new([new(0x08000004, [1, 2, 3])], [], [])));
        var decoded = offline.Decode();
        Assert.Equal(snapshot.Causes(), decoded.Causes());
        Assert.Equal(snapshot.Frame!.Pc, decoded.Frame!.Pc);
        Assert.Equal(snapshot.Registers, decoded.Registers);
        Assert.Null((offline with { Cfsr = 0x1000 }).Decode().Frame);
        Assert.Throws<InvalidDataException>(() => (offline with { StackWords = [1] }).Decode());
        Assert.Throws<InvalidDataException>(() => (offline with { Registers = [] }).Decode());
        Assert.Throws<InvalidDataException>(() => LyLinkFaultRecord.Parse(new string('a', 32769)));
    }
}
