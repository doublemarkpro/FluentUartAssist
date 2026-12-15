using FluentUartAssist.Core;
using Xunit;
namespace FluentUartAssist.Tests;

public sealed class AdvancedTests
{
    [Theory]
    [InlineData(ModbusMode.Rtu)]
    [InlineData(ModbusMode.Ascii)]
    [InlineData(ModbusMode.Tcp)]
    public void IdentityAndAdvancedRequestsRoundTrip(ModbusMode mode)
    {
        var bank = new SlaveStations(SlaveProfile.Example());
        byte[] Run(byte fn, string address, string argument)
        {
            var cmd = new ModbusRequest(mode, fn, "1", address, argument);
            var result = bank.Process(cmd.Body(), mode != ModbusMode.Tcp);
            if (mode != ModbusMode.Tcp)
            {
                var parser = new SlaveFramer(mode);
                Assert.Single(parser.Append(cmd.Build()));
            }
            return ModbusClient.Parse(cmd, cmd.Body(), cmd.Build(), cmd.Encode(result.Body));
        }
        string text = ModbusIdentity.Describe(43, Run(43, "0", "1"));
        Assert.Contains("FluentUartAssist", text);
        Assert.Contains("Virtual IO", text);
        Assert.Throws<DeviceException>(() => Run(43, "12", "4"));
        Assert.Empty(Run(22, "4", "0xFF00 0x34"));
        Assert.Equal(new byte[] { 0x41, 0x34, 0xAB, 0xCD }, Run(23, "4", "2 5 0xABCD"));
        if (mode != ModbusMode.Tcp)
        {
            Assert.Equal(new byte[] { 1, 255 }, Run(17, "0", ""));
            Assert.Equal(new byte[] { 1, 2 }, Run(8, "0", "258"));
        }
        else Assert.Throws<ArgumentException>(() => Run(8, "0", "0"));
    }

    [Fact]
    public void IdentityRejectsTruncatedValuesAndOutOfRangeWrites()
    {
        var cmd = new ModbusRequest(ModbusMode.Rtu, 43, "1", "0", "1");
        Assert.Throws<InvalidDataException>(() => ModbusClient.Parse(cmd, cmd.Body(), cmd.Build(), cmd.Encode([1,43,14,1,129,0,0,1,0,12,70])));
        Assert.Throws<ArgumentException>(() => (cmd with { Function = 23, Argument = "1 65535 1 2" }).Build());
    }
}
