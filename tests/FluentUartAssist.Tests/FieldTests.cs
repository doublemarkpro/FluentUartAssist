using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class FieldTests
{
    [Theory]
    [InlineData("ABCD", "41CC0000")]
    [InlineData("BADC", "CC410000")]
    [InlineData("CDAB", "000041CC")]
    [InlineData("DCBA", "0000CC41")]
    [InlineData("CADB", "CC004100")]
    public void ByteOrderIsPerField(string order, string hex)
    {
        var f = new PayloadField { Type = ValueTypeCode.Float32, Order = order, ByteOffset = 1 };
        Assert.Equal(25.5, f.Decode([255, .. Convert.FromHexString(hex)]).Number);
    }

    [Theory]
    [InlineData(ValueTypeCode.Int8, "FF", "-1")]
    [InlineData(ValueTypeCode.UInt8, "FF", "255")]
    [InlineData(ValueTypeCode.UInt16, "FFFF", "65535")]
    [InlineData(ValueTypeCode.Int16, "8000", "-32768")]
    [InlineData(ValueTypeCode.Int32, "FFFFFFFF", "-1")]
    [InlineData(ValueTypeCode.UInt32, "FFFFFFFF", "4294967295")]
    [InlineData(ValueTypeCode.Int64, "8000000000000000", "-9223372036854775808")]
    [InlineData(ValueTypeCode.UInt64, "FFFFFFFFFFFFFFFF", "18446744073709551615")]
    [InlineData(ValueTypeCode.Float64, "3FF0000000000000", "1")]
    [InlineData(ValueTypeCode.ASCII, "41420000", "AB")]
    [InlineData(ValueTypeCode.HEX, "FF00", "FF 00")]
    [InlineData(ValueTypeCode.UTF8, "E4B8AD", "中")]
    [InlineData(ValueTypeCode.BCD, "0042", "0042")]
    public void SupportedRepresentations(ValueTypeCode type, string data, string text)
    {
        var f = new PayloadField { Type = type, Length = data.Length / 2 };
        Assert.Equal(text, f.Decode(Convert.FromHexString(data)).Text);
    }

    [Fact]
    public void PermuteEightBytesAndExtractBits()
    {
        Assert.Equal("1", new PayloadField { Type = ValueTypeCode.Float64, Order = "HGFEDCBA" }.Decode([0,0,0,0,0,0,240,63]).Text);
        var mask = new PayloadField { Type = ValueTypeCode.BitField, Bit = 4, Bits = 3, Labels = "A,B,C" };
        Assert.Equal("5 A · C", mask.Decode([0, 0x50]).Text);
        Assert.Equal(1, (mask with { Type = ValueTypeCode.Bool, Bit = 15 }).Decode([0x80, 0]).Number);
        Assert.Throws<ArgumentException>(() => (mask with { Bit = 14 }).Validate(2));
    }

    [Fact]
    public void BadBytesAndMalformedDefinitionsDoNotGivePlausibleNumbers()
    {
        Assert.Null(new PayloadField { Type = ValueTypeCode.BCD }.Decode([0xFF, 1]).Number);
        Assert.Equal("无效 UTF-8", new PayloadField { Type = ValueTypeCode.UTF8 }.Decode([0xff, 1]).Status);
        Assert.Null(new PayloadField { Type = ValueTypeCode.Float32 }.Decode([0x7f,0x80,0,0]).Number);
        Assert.Throws<ArgumentException>(() => new PayloadField { Order = "AA" }.Validate(2));
        Assert.Throws<ArgumentException>(() => new PayloadField { ByteOffset = int.MaxValue }.Validate(2));
        Assert.Throws<ArgumentException>(() => new PayloadField { Low = 12, High = 10 }.Validate(2));
    }

    [Fact]
    public void CoilFieldsCannotReadUnusedPadding()
    {
        var flag = new PayloadField { Type = ValueTypeCode.Bool, Bit = 0, ByteOffset = 1, Length = 1 };
        var group = new PollGroup { Function = 1, Count = 9, Fields = [flag] };
        group.Validate();
        Assert.Throws<ArgumentException>(() => (group with { Fields = [flag with { Bit = 1 }] }).Validate());
    }

    [Fact]
    public void EngineeringUnitsAndLimitsUseConvertedValues()
    {
        var f = new PayloadField { Scale = 0.1, Bias = -10, Digits = 2, Low = 10, High = 25 };
        Assert.Equal("45.50", f.Decode([2, 43]).Text);
        Assert.Equal("高报警", f.Decode([2, 43]).Status);
        Assert.Equal("低报警", f.Decode([0, 120]).Status);
        Assert.Equal("正常", f.Decode([0, 200]).Status);
    }
}
