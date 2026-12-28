using System.Text;
using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class MqttMessageTests
{
    private static readonly DateTime Time = new(2026, 12, 28, 10, 6, 35, 515);

    private static MqttMessage Receive(string text) =>
        new(new(Time, "device/yhdebug", Direction.RX, Encoding.UTF8.GetBytes(text), ""), WireFormat.Text, Charset.Utf8);

    [Fact]
    public void LongPayloadHasCompactPreviewButSearchAndCopyUseTheWholeMessage()
    {
        string payload = "A\r\n" + new string('B', 252) + "😀" + new string('C', 9000) + "尾部 END";
        var row = Receive(payload);
        Assert.Equal("10:06:35.515", row.Time);
        Assert.True(row.IsReceive);
        Assert.DoesNotContain('\n', row.BodyPreview);
        Assert.EndsWith("B…", row.BodyPreview);
        Assert.True(row.Matches(null, "YhDebug"));
        Assert.True(row.Matches(Direction.RX, "尾部 end"));
        Assert.False(row.Matches(Direction.TX, "尾部"));
        Assert.Equal("10:06:35.515   RX   device/yhdebug    " + payload, row.LogLine);
    }

    [Fact]
    public void PrettyViewKeepsValuesAndOriginalIncludingDuplicateProperties()
    {
        const string json = """{"测试":["启动",0.002],"id":1,"id":2}""";
        var row = Receive(json);
        string pretty = Assert.IsType<string>(row.PrettyJson());
        Assert.Contains('\n', pretty);
        Assert.Contains("启动", pretty);
        using var doc = JsonDocument.Parse(pretty);
        Assert.Equal(3, doc.RootElement.EnumerateObject().Count());
        Assert.Equal(json, row.Body);
        Assert.Equal(Encoding.UTF8.GetBytes(json), row.Entry.Bytes);
        Assert.Null(Receive("{bad}").PrettyJson());
        Assert.Null(Receive("[" + new string(' ', 131072) + "]").PrettyJson());
    }

    [Fact]
    public void DecodesEachMessageIndependentlyAndKeepsEmptyPublishesDistinctFromNotices()
    {
        var tx = new NetworkEvent(Time, "sensor/temp", Direction.TX, Charset.Gbk.EncodingFor().GetBytes("测试\0"), "");
        var row = new MqttMessage(tx, WireFormat.Text, Charset.Gbk);
        Assert.Equal("测试\\x00", row.Body);
        Assert.True(row.IsSend);
        Assert.Equal(Packet.FormatHex(tx.Bytes), new MqttMessage(tx, WireFormat.Hex, Charset.Gbk).Body);
        var empty = Receive("");
        Assert.Equal("（空消息）", empty.BodyPreview);
        Assert.Empty(empty.Body);
        Assert.Equal("0 B", empty.Size);
        var notice = new MqttMessage(new(Time, "", null, [], "断开"), WireFormat.Hex, Charset.Utf8);
        Assert.True(notice.IsNotice);
        Assert.False(notice.Matches(Direction.RX, ""));
        Assert.Equal("断开", notice.Body);
        Assert.Equal("", notice.Size);
    }
}
