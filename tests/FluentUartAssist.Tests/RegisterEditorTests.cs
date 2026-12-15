using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class RegisterEditorTests
{
    [Theory]
    [InlineData(1, "00001")]
    [InlineData(2, "10001")]
    [InlineData(3, "40001")]
    [InlineData(4, "30001")]
    public void AddressViewsKeepProtocolAddress(byte function, string first)
    {
        Assert.Equal(first, RegisterAddress.Format(0, function, AddressView.Plc));
        foreach (var mode in Enum.GetValues<AddressView>())
        foreach (int address in new[] { 0, 1, 9998, 9999, 65535 })
            Assert.Equal(address, RegisterAddress.Parse(RegisterAddress.Format(address, function, mode), function, mode));
        Assert.Equal(0, RegisterAddress.Parse("400001", 3, AddressView.Plc));
        Assert.Equal(16, RegisterAddress.Parse("10", 3, AddressView.Hex));
        Assert.Throws<ArgumentException>(() => RegisterAddress.Parse("30001", 3, AddressView.Plc));
        Assert.Throws<ArgumentException>(() => RegisterAddress.Parse("40000", 3, AddressView.Plc));
        Assert.Throws<ArgumentException>(() => RegisterAddress.Parse("0", 3, AddressView.One));
    }

    [Theory]
    [InlineData(ValueTypeCode.Float32, "BCDA", "25.5")]
    [InlineData(ValueTypeCode.Float32, "CDAB", "-1.25")]
    [InlineData(ValueTypeCode.Float64, "BCDEFGHA", "3.14159")]
    [InlineData(ValueTypeCode.UInt32, "ABCD", "4294967295")]
    [InlineData(ValueTypeCode.Int32, "BADC", "-2147483648")]
    [InlineData(ValueTypeCode.Int16, "BA", "-32768")]
    [InlineData(ValueTypeCode.UInt64, "HGFEDCBA", "18446744073709551615")]
    [InlineData(ValueTypeCode.Int64, "", "-9223372036854775808")]
    public async Task WritesRoundTripThroughSimulatedRegisters(ValueTypeCode type, string order, string value)
    {
        var group = new PollGroup { Address = 7, Addressing = AddressView.Plc };
        var field = new PayloadField { Type = type, Order = order, ByteOffset = 2 };
        using var demo = new DemoModbusClient();
        foreach (var mode in Enum.GetValues<ModbusMode>())
        {
            var cmd = RegisterWriter.Prepare(group, field, value, "", mode);
            Assert.Equal("8", cmd.Address);
            Assert.Equal(field.Size == 2 ? 6 : 16, cmd.Function);
            await demo.ExecuteAsync(cmd, 1500);
            Assert.Equal(value, field.Decode(await demo.ExecuteAsync(group.Read(mode), 1500)).Text);
        }
    }

    [Fact]
    public void OlderTemplatesLoadWithZeroBasedAddressesAndNewSettingsRoundTrip()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Version":1,"Groups":[{"Address":5,"Count":2}]}""");
            var old = DeviceTemplate.Load(path).Groups.Single();
            Assert.Equal(AddressView.Zero, old.Addressing);
            Assert.Equal(0, old.Retries);
            var edited = old with { Addressing = AddressView.Plc, Gap = 15, Retries = 2, FailureLimit = 4, ProbePeriod = 8000, Priority = 2 };
            new DeviceTemplate(1, [edited]).Save(path);
            var saved = DeviceTemplate.Load(path).Groups.Single();
            Assert.Equal("40006", saved.DisplayAddress(0));
            Assert.Equal("5", saved.Read(ModbusMode.Rtu).Address);
            Assert.Equal((15, 2, 4, 8000, 2), (saved.Gap, saved.Retries, saved.FailureLimit, saved.ProbePeriod, saved.Priority));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ExplicitInverseIsRequiredForExpressions()
    {
        var field = new PayloadField { Scale = 0.1 };
        string Encode(PayloadField f, string text, string inverse = "") =>
            RegisterWriter.Prepare(new(), f, text, inverse, ModbusMode.Rtu).Argument;
        Assert.Equal("0x0131", Encode(field, "30.5"));
        Assert.Equal("0x0003", Encode(field with { Bias = 2 }, "2.3"));
        var nonlinear = field with { Expression = "x * x" };
        Assert.Throws<ArgumentException>(() => Encode(nonlinear, "10"));
        Assert.Equal("0x000A", Encode(nonlinear, "10", "x"));
        Assert.Throws<ArgumentException>(() => Encode(field, "-1"));
        Assert.Throws<ArgumentException>(() => Encode(field, "6553.6"));
        Assert.Throws<ArgumentException>(() => Encode(field, "1.05"));
        Assert.Throws<ArgumentException>(() => Encode(field with { ByteOffset = 1 }, "1"));
        Assert.Throws<ArgumentException>(() => Encode(field with { Type = ValueTypeCode.UInt8 }, "1"));
        Assert.Throws<ArgumentException>(() => RegisterWriter.Prepare(new() { Function = 4 }, field, "1", "", ModbusMode.Rtu));
    }
}
