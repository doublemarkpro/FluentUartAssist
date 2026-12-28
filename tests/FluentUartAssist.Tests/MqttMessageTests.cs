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
    public void ParsedFieldsRetainTypesPathsAndOriginalNumbers()
    {
        const string json = """{"dev":"温度计","data":{"v":3.310,"ok":true,"v":1e-8},"pins":[{"a.b":null},"x\n中文"]}""";
        var message = Receive("\uFEFF" + json);
        var doc = Assert.IsType<MqttJsonDocument>(message.ParseJson());
        Assert.Equal("\uFEFF" + json, message.Body);
        Assert.Equal(new[] { "3.310", "1e-8" }, doc.Fields.Where(x => x.Path == "$.data.v").Select(x => x.Value));
        Assert.Equal("布尔", doc.Fields.Single(x => x.Name == "ok").Type);
        var data = doc.Fields.Single(x => x.Name == "data");
        Assert.Equal(3, data.Count);
        data.Toggle();
        Assert.DoesNotContain(doc.Fields, x => x.Name == "ok");
        doc.Fields.Single(x => x.Path == "$.pins[0]").Toggle();
        var child = doc.Fields.Single(x => x.Name == "a.b");
        Assert.Equal("$.pins[0][\"a.b\"]", child.Path);
        Assert.Equal("null", child.Value);
        var text = doc.Fields.Single(x => x.Path == "$.pins[1]");
        Assert.Equal("x\n中文", text.Value);
        Assert.Equal(@"x\n中文", text.Display);
        Assert.Equal(1, text.Depth);
        data.Toggle();
        Assert.Equal("true", doc.Fields.Single(x => x.Name == "ok").Display);
    }

    [Fact]
    public void ArrayRootEmptyStructuresAndOversizeInputsHaveSafeViews()
    {
        var items = Receive("""[{"id":1},[],{}]""").ParseJson()!.Fields.ToArray();
        Assert.Equal("$[0].id", items[1].Path);
        Assert.Equal("数组", items[2].Type);
        Assert.Equal("对象", items[3].Type);
        Assert.Equal("[]", Assert.Single(Receive("[]").ParseJson()!.Fields).Value);
        var array = Receive("{\"data\":[" + string.Join(",", Enumerable.Range(0, 500)) + "]}").ParseJson()!;
        var head = Assert.Single(array.Fields);
        Assert.False(head.Expanded);
        head.Toggle();
        Assert.Equal("499", array.Fields.Last().Value);
        Assert.Null(Receive(new string('[', 33) + new string(']', 33)).ParseJson());
        Assert.Null(Receive("plain text").ParseJson());
        Assert.Null(Receive("""{"text":"\uD800"}""").ParseJson());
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
