using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class TerminalTextTests
{
    private static TrafficEntry Entry(int n, string value, Direction direction = Direction.RX, int session = 0) =>
        new(n, DateTime.UnixEpoch.AddMilliseconds(n), direction, Encoding.UTF8.GetBytes(value), session);

    [Fact]
    public void CrlfAcrossReadsIsOneParagraphAndEmptyLinesSurvive()
    {
        var text = new TerminalText(WireFormat.Text, Charset.Utf8, false, new(Layout: LogLayout.Compact), null);
        var result = text.Append(Entry(1, "第一行\r")).Text + text.Append(Entry(2, "\n")).Text
            + text.Append(Entry(3, "second\n\nthird\rend\tA\0")).Text;
        Assert.Equal("↙ RX   第一行\r↙ RX   second\r\rthird\rend\tA\\x00", result);
        Assert.Equal("a\r\nb\r\nc\r\nd", TerminalText.ClipboardText("a\rb\nc\r\nd"));
    }

    [Fact]
    public void TransmitDoesNotBreakAReceiveDelimiterAndDelayedLfDoesNotAddABlankLine()
    {
        var text = new TerminalText(WireFormat.Text, Charset.Utf8, false, new(Layout: LogLayout.Compact), null);
        Assert.Equal("↙ RX   a\r", text.Append(Entry(1, "a\r")).Text);
        Assert.Equal("↗ TX   b\r", text.Append(Entry(2, "b\r\n", Direction.TX)).Text);
        Assert.Equal("↙ RX   c", text.Append(Entry(3, "\nc")).Text);
        Assert.Equal("\r", text.Append(Entry(400, "\n")).Text);
        Assert.Equal("↙ RX   d\r", text.Append(Entry(401, "d\r")).Text);
        Assert.EndsWith("\r", text.Append(Entry(402, "\n", session: 1)).Text);
    }

    [Fact]
    public void KeepLiteralBackslashesAndOnlyEscapeActualBytesWhenRequested()
    {
        var plain = new TerminalText(WireFormat.Text, Charset.Utf8, false, new(Labels:false), null);
        var visible = new TerminalText(WireFormat.Text, Charset.Utf8, false, new(Labels:false, Escaped:true), null);
        var input = Entry(1, "raw\\r\\n\r\nnext");
        Assert.Equal("raw\\r\\n\rnext", plain.Append(input).Text);
        Assert.Equal("raw\\r\\n\\r\\nnext", visible.Append(input).Text);
    }

    [Fact]
    public void NoFakeBreakInsideFragmentedUtf8OrBetweenCrAndLf()
    {
        var vm = new TerminalViewModel();
        vm.Reformat(WireFormat.Text, false, Charset.Utf8, new(Labels:false), Direction.RX);
        var bytes = Encoding.UTF8.GetBytes("数值=42\r\n");
        foreach (byte b in bytes)
        {
            vm.Log.Append(Direction.RX, [b]);
            vm.Log.Append(Direction.TX, "x"u8);
            vm.Refresh();
        }
        Assert.Equal("数值=42\r", vm.Text);
        vm.Reformat(WireFormat.Hex, false, Charset.Gbk, new(Labels:false), Direction.TX);
        Assert.All(vm.Text.Split('\r'), s => Assert.Equal("78", s));
    }

    [Fact]
    public void SelectionOffsetsUseDocumentUnitsAndSearchHonorsCase()
    {
        var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, true, new(Layout: LogLayout.Compact), null);
        var first = fmt.Append(Entry(1, "Test 中文😀"));
        var next = fmt.Append(Entry(2, "test", Direction.TX));
        Assert.Equal("Test 中文😀", first.Text[first.BodyStart..]);
        Assert.Equal("↗ TX   ", next.Text[next.LabelStart..next.BodyStart]);
        Assert.Equal('\r', next.Text[0]);
        string both = first.Text + next.Text;
        Assert.Equal([first.BodyStart, first.Text.Length + next.BodyStart], TerminalText.Matches(both, "TEST", false));
        Assert.Equal([first.BodyStart], TerminalText.Matches(both, "Test", true));
        Assert.Empty(TerminalText.Matches(both, "", false));
    }

    [Fact]
    public void LongRecordsKeepTheirTailAndRollingChangesMatchWholeDocument()
    {
        var vm = new TerminalViewModel();
        string doc = "";
        void Update()
        {
            var change = vm.Refresh()!.Value;
            doc = doc[change.Removed..] + string.Concat(change.Added.Select(f => f.Text));
            Assert.Equal(vm.Text, doc);
            Assert.Equal(doc.Length, vm.Length);
        }
        vm.Log.Append(Direction.RX, Encoding.UTF8.GetBytes(new string('a', 12000) + "END\n"));
        Update();
        Assert.EndsWith("END\r", doc);
        for (int j = 0; j < 40; j++)
        {
            for (int i = 0; i < 50; i++) vm.Log.Append(Direction.RX, "hello\r\n"u8);
            Update();
        }
        Assert.DoesNotContain("END", doc);
        for (int j = 0; j < 16; j++) vm.Log.Append(Direction.TX, new byte[16384]);
        Update();
        Assert.InRange(vm.Length, 1, 524288);
        vm.Clear();
        Assert.Equal(0, vm.Length);
        Assert.Empty(vm.Text);
    }

    [Fact]
    public void RichTextEscapesSerialInputAndLocalizedFamilyNames()
    {
        var style = new TerminalStyle(Chinese: "华文隶书");
        var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, false, style, null);
        var row = fmt.Append(Entry(1, "{\\rtf1\\b} 温度=22\r\n"));
        var rtf = TerminalRtf.Build([row], style, 0, 0x333333, 0x123456, 0xabcdef);
        Assert.Contains(@"\{\\rtf1\\b\}", rtf);
        Assert.Contains(@"\red18\green52\blue86;", rtf);
        Assert.Contains(@"\f1 \u28201?", rtf);
        Assert.Contains(@"\par ", rtf);
        Assert.DoesNotContain(@"\u", rtf[..rtf.IndexOf(@"{\colortbl", StringComparison.Ordinal)].Replace(@"\uc1", ""));
        Assert.All(rtf, ch => Assert.True(char.IsAscii(ch)));
    }

    [Fact]
    public void CompactIsTheDefaultAndGroupedIsRememberedAfterUpgrade()
    {
        string path = Path.GetTempFileName();
        try
        {
            Assert.Equal(LogLayout.Compact, new Preferences().Terminal.Layout);
            File.WriteAllText(path, """{"Terminal":{"Grouped":true,"Size":18,"Chinese":"宋体","FullDate":false}}""");
            var upgraded = Preferences.Load(path);
            Assert.Equal(new TerminalStyle(Chinese: "宋体", Size: 18, FullDate: false), upgraded.Terminal);
            var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, false, upgraded.Terminal, null);
            Assert.Equal("↙ RX   OK", fmt.Append(Entry(1, "OK")).Text);

            var grouped = upgraded with { Terminal = upgraded.Terminal with { Layout = LogLayout.Grouped } };
            LocalFiles.Save(path, grouped);
            Assert.Equal(grouped, Preferences.Load(path));
            Assert.Equal(LogLayout.Compact, (new TerminalStyle(Layout: (LogLayout)99)).Validated().Layout);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RestoreFontChoicesAndHandleCorruptValues()
    {
        string path = Path.GetTempFileName();
        try
        {
            var prefs = new Preferences { Terminal = new("Courier New", "宋体", 18, true, false) };
            LocalFiles.Save(path, prefs);
            Assert.Equal(prefs, Preferences.Load(path));
            LocalFiles.Save(path, new Preferences { Terminal = new("", "bad#font", 9000) });
            Assert.Equal(new TerminalStyle(Size: 30), Preferences.Load(path).Terminal);
        }
        finally { File.Delete(path); }
    }
}
