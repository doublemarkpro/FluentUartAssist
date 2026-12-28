using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LogicCopyTests
{
    private static LogicFrame Frame(params byte[] bytes) =>
        new("UART", 3, bytes.Select((b, i) => new LogicSymbol(i, i + 1, b)).ToArray(), "");

    [Fact]
    public void CopyUsesVisibleOrderAndPreservesDuplicatesWithoutHiddenRows()
    {
        var ok = Frame("OK\r\n"u8.ToArray());
        var at = Frame("AT\r\n"u8.ToArray());
        LogicLine[] lines = [new(5, "4.002", "CH3 UART", ok), new(0, "4.002", "CH1 UART", at),
            new(2, "4.002", "CH3 UART", ok)];
        Assert.Equal("4.002\tCH1 UART\tAT\\r\\n\r\n4.002\tCH3 UART\tOK\\r\\n\r\n4.002\tCH3 UART\tOK\\r\\n",
            LogicLine.Copy(lines, LogicCopyFormat.Rows));
        Assert.Equal("AT\\r\\n\r\nOK\\r\\n\r\nOK\\r\\n", LogicLine.Copy(lines, LogicCopyFormat.Data));
        Assert.Equal("41 54 0D 0A\r\n4F 4B 0D 0A\r\n4F 4B 0D 0A", LogicLine.Copy(lines, LogicCopyFormat.Hex));
        Assert.Empty(LogicLine.Copy([], LogicCopyFormat.Rows));
    }

    [Fact]
    public void CopyKeepsLongUtf8DataAndEscapesLineBreaksAndTabs()
    {
        string message = new string('X', 89) + "设备启动\t完成\r\n";
        var row = new LogicLine(7, "1.234", "CH3\t日志", Frame(Encoding.UTF8.GetBytes(message)));
        Assert.DoesNotContain("完成", row.Describe(90));
        Assert.Equal(LogicText.SingleLine(message), LogicLine.Copy([row], LogicCopyFormat.Data));
        Assert.Equal("1.234\tCH3\\t日志\t" + LogicText.SingleLine(message), LogicLine.Copy([row], LogicCopyFormat.Rows));
    }

    [Fact]
    public void CopyIncludesAnalysisOnFullRowsButRawHexAlwaysUsesOriginalBytes()
    {
        var frame = Frame(0xAA, 0xAB, 0, 0xFF) with
        {
            Category = "协议", Meaning = "登录\n请求", Error = "校验异常", Format = LogicRadix.Decimal
        };
        var line = new LogicLine(0, "2.000", "CH3 模组", frame);
        Assert.Equal("2.000\tCH3 模组\t⚠ 校验异常   协议  ·  登录\\n请求   170 171 0 255",
            LogicLine.Copy([line], LogicCopyFormat.Rows));
        Assert.Equal("170 171 0 255", LogicLine.Copy([line], LogicCopyFormat.Data));
        Assert.Equal("AA AB 00 FF", LogicLine.Copy([line], LogicCopyFormat.Hex));
    }
}
