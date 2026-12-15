using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class CommandTests
{
    [Theory]
    [InlineData(Checksum.Modbus, "C4 0B")]
    [InlineData(Checksum.Sum8, "06")]
    [InlineData(Checksum.Xor8, "00")]
    public void ChecksumMatchesFinalBytes(Checksum check, string suffix)
    {
        var spec = new CommandSpec("read", "01 03 00 00 00 02", WireFormat.Hex, Check: check);
        var packet = spec.Build();
        Assert.Equal(suffix, packet.Suffix);
        Assert.Equal(spec.Payload + " " + suffix, Packet.FormatHex(packet.Bytes));
    }

    [Fact]
    public void EscapesAllowArbitraryBytesAndCrcCoversEnding()
    {
        var raw = new CommandSpec("command", @"A\xFF\0\t\\", Ending: LineEnding.CrLf, Escapes: true, Check: Checksum.Sum8);
        Assert.Equal("41 FF 00 09 5C 0D 0A BC", Packet.FormatHex(raw.Build().Bytes));
        Assert.NotNull((raw with { Payload = @"\xG1" }).Build().Error);
        Assert.NotNull((raw with { Payload = @"\" }).Build().Error);
    }

    [Fact]
    public async Task StoppingTimerPreventsLaterWrites()
    {
        var log = new TrafficLog();
        await using var session = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        using var cancel = new CancellationTokenSource();
        var repeat = Transmissions.RepeatAsync(session, [1], 20, cancel.Token);
        using var timeout = new CancellationTokenSource(3000);
        while (log.State.Tx < 3) await Task.Delay(10, timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repeat);
        var previous = log.State.Tx;
        await Task.Delay(80);
        Assert.Equal(previous, log.State.Tx);
    }

    [Fact]
    public void SavedCommandsRetainWireSettings()
    {
        var file = Path.GetTempFileName();
        try
        {
            var commands = CommandSpec.Examples();
            LocalFiles.Save(file, commands);
            Assert.Equal(commands, CommandSpec.Load(file));
        }
        finally { File.Delete(file); }
    }
}
