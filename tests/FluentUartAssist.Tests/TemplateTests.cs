using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class TemplateTests
{
    [Theory]
    [InlineData("(x - 4000) * 100 / 16000", 12000, 50)]
    [InlineData("(x >> 4) & 0x0F", 0xAF, 10)]
    [InlineData("x * 0.1", 555, 55.5)]
    [InlineData(" ( x + 2 * 4 ) << 1 ", 1, 18)]
    [InlineData("~x & 0xFF", 1, 254)]
    [InlineData("x % 4 | 0x10", 13, 17)]
    public void Arithmetic(string formula, double x, double expected) =>
        Assert.Equal(expected, Formula.Compile(formula)(x), 8);

    [Theory]
    [InlineData("x +")]
    [InlineData("Math.Sin(x)")]
    [InlineData("x();")]
    [InlineData("1 <<")]
    [InlineData("x>4")]
    [InlineData("x && 2")]
    [InlineData("((((((((((((((((((((((((((((((x))))))))))))))))))))))))))))))")]
    public void RejectsUnsupportedSyntax(string formula) => Assert.Throws<ArgumentException>(() => Formula.Compile(formula));

    [Fact]
    public void FormulaRunsBeforeScalingAndAlarms()
    {
        var field = new PayloadField { Expression = "100 / x", Scale = 2, Bias = 1, Low = 20 };
        Assert.Equal("除零或溢出", field.Decode([0,0]).Status);
        Assert.Equal("21", field.Decode([0,10]).Text);
        Assert.Equal("低报警", field.Decode([0,20]).Status);
    }

    [Fact]
    public void JsonRoundTripAndValidation()
    {
        string path = Path.GetTempFileName();
        try
        {
            var demo = PollGroup.Demo();
            var payload = new DeviceTemplate(1, [demo, new() { Name = "设备 2", Fields = [new() { Expression = "x + 1" }] }]);
            payload.Save(path);
            var loaded = DeviceTemplate.Load(path);
            Assert.Equal(demo.Fields, loaded.Groups[0].Fields);
            Assert.Equal("6", loaded.Groups[1].Fields[0].Decode([0, 5]).Text);
            Assert.Throws<ArgumentException>(() => new DeviceTemplate(1, [demo, demo]).Save(path));
            Assert.Throws<ArgumentException>(() => (demo with { Count = 1 }).Validate());
            Assert.Equal(2, DeviceTemplate.Load(path).Groups.Length);
            File.WriteAllText(path, """{"Version":1,"Groups":[null]}""");
            Assert.Throws<ArgumentException>(() => DeviceTemplate.Load(path));
        }
        finally { File.Delete(path); }
    }
}
