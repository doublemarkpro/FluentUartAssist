using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class ToolboxTests
{
    [Fact]
    public void PresetsMatchStandardCheckValues()
    {
        uint[] expected = [0x4b37, 0x44c2, 0xbb3d, 0x29b1, 0x31c3, 0x906e, 0x2189, 0xf4, 0xa1,
            0xcbf43926, 0xe3069283, 0xdd, 0x1dd, 0x31, 0x23];
        Assert.Equal(expected, CheckAlgorithm.Presets.Select(a => a.Calculate("123456789"u8)).ToArray());
    }

    [Fact]
    public void CustomParametersAndOrderAreSeparate()
    {
        var modbus = CheckAlgorithm.Presets[0];
        var bytes = CheckAlgorithm.Input("01 03 00 00 00 01", true);
        var value = modbus.Calculate(bytes);
        Assert.Equal("84 0A", Packet.FormatHex(modbus.ToBytes(value, false)));
        Assert.Equal("0A 84", Packet.FormatHex(modbus.ToBytes(value, true)));
        var custom = modbus.Crc! with { Initial = 0, XorOut = CheckAlgorithm.ParseHex("FFFF") };
        Assert.Equal(0x44c2u, custom.Calculate(CheckAlgorithm.Input("123456789", false)));
        Assert.Throws<ArgumentException>(() => (custom with { Initial = 65536 }).Calculate(bytes));
        Assert.Throws<ArgumentException>(() => (custom with { Polynomial = 0 }).Calculate(bytes));
        Assert.Throws<ArgumentException>(() => CheckAlgorithm.Input("中文", false));
        Assert.Throws<ArgumentException>(() => CheckAlgorithm.Input("01 A", true));
        Assert.Throws<ArgumentException>(() => CheckAlgorithm.ParseHex("0xG"));
    }

    [Fact]
    public void AsciiCoversAllBytesWithoutChangingEarlierText()
    {
        Assert.Equal(128, AsciiCode.All.Count);
        Assert.Equal("NUL", AsciiCode.All[0].Symbol);
        Assert.Equal("DEL", AsciiCode.All[127].Symbol);
        Assert.Equal("SPACE", AsciiCode.All[32].Symbol);
        var cr = AsciiCode.All[13];
        Assert.True(cr.Matches("cr") && cr.Matches("0x0D") && cr.Matches(@"\r"));
        Assert.Equal("015", cr.Octal);
        Assert.Equal("00001101", cr.Binary);
        var text = new CommandSpec("test", @"\n");
        var raw = new CommandSpec("test", "", WireFormat.Hex);
        foreach (var code in AsciiCode.All)
        {
            text = code.AppendTo(text);
            raw = code.AppendTo(raw);
        }
        Assert.Equal(Enumerable.Range(0, 128).Select(i => (byte)i), raw.Build().Bytes);
        Assert.Equal(new byte[] { 92, 110 }.Concat(raw.Build().Bytes), text.Build().Bytes);
        Assert.Throws<ArgumentException>(() => cr.AppendTo(raw with { Payload = "3" }));
    }

    [Fact]
    public void ModbusReferenceFrames()
    {
        var read = new ModbusRequest(ModbusMode.Rtu, 3, "0x01", "0x0000", "1");
        Assert.Equal("01 03 00 00 00 01 84 0A", Packet.FormatHex(read.Build()));
        Assert.Equal("01 03 00 00 00 02 C4 0B", Packet.FormatHex((read with { Argument = "2" }).Build()));
        Assert.Equal(":010300000001FB\r\n"u8.ToArray(), (read with { Mode = ModbusMode.Ascii }).Build());
        Assert.Equal("12 34 00 00 00 06 01 03 00 00 00 01",
            Packet.FormatHex((read with { Mode = ModbusMode.Tcp, Transaction = "0x1234" }).Build()));
    }

    [Theory]
    [InlineData(1, "2000", "01 00 13 07 D0")]
    [InlineData(2, "0x08", "02 00 13 00 08")]
    [InlineData(3, "125", "03 00 13 00 7D")]
    [InlineData(4, "1", "04 00 13 00 01")]
    [InlineData(5, "1", "05 00 13 FF 00")]
    [InlineData(5, "0", "05 00 13 00 00")]
    [InlineData(6, "0xABCD", "06 00 13 AB CD")]
    [InlineData(15, "1,0,1,1,0,0,1,1,1,0", "0F 00 13 00 0A 02 CD 01")]
    [InlineData(16, "0x1234 255，0", "10 00 13 00 03 06 12 34 00 FF 00 00")]
    public void FunctionPayloads(int function, string data, string expected)
    {
        var req = new ModbusRequest(ModbusMode.Tcp, (byte)function, "0xff", "19", data);
        byte[] bytes = req.Build();
        Assert.Equal(bytes.Length - 6, bytes[5]);
        Assert.Equal(255, bytes[6]);
        Assert.Equal(expected, Packet.FormatHex(bytes[7..]));
    }

    [Theory]
    [InlineData(1, "1", "0", "2001")]
    [InlineData(2, "0", "1", "8")]
    [InlineData(3, "1", "0xffff", "2")]
    [InlineData(4, "1", "0", "126")]
    [InlineData(5, "1", "0", "2")]
    [InlineData(6, "1", "1", "0x10000")]
    [InlineData(15, "1", "0", "0,2")]
    [InlineData(16, "1", "0", " ")]
    [InlineData(3, "248", "0", "1")]
    [InlineData(3, "1", "-1", "1")]
    [InlineData(99, "1", "0", "1")]
    public void BadRequestsCannotGenerateFrames(int function, string unit, string addr, string data) =>
        Assert.Throws<ArgumentException>(() => new ModbusRequest(ModbusMode.Rtu, (byte)function, unit, addr, data).Build());

    [Theory]
    [InlineData(15, 1968)]
    [InlineData(16, 123)]
    public void MultipleWriteSizeBounds(int function, int max)
    {
        var args = string.Join(" ", Enumerable.Repeat("1", max));
        var req = new ModbusRequest(ModbusMode.Rtu, (byte)function, "0", "0", args);
        Assert.Equal(255, req.Build().Length);
        Assert.Throws<ArgumentException>(() => (req with { Argument = args + " 1" }).Build());
    }
}
