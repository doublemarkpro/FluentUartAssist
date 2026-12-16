using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class AppearanceAndLibraryTests
{
    [Fact]
    public void MovingAndDeletingKeepsIdenticalButUnselectedRowsAndPreservesOrder()
    {
        var first = new CommandSpec("Test", "AT", Trigger: "OK", DelayMs: 50);
        var duplicate = first with { };
        var other = new CommandSpec("ID", "ATI", Group: "分组二", RepeatCount: 5);
        CommandSpec[] source = [first, duplicate, other];
        var moved = CommandLibrary.Change(source, [other, first], "  新组  ");
        Assert.Equal(first with { Group = "新组" }, moved[0]);
        Assert.Same(duplicate, moved[1]);
        Assert.Equal(other with { Group = "新组" }, moved[2]);
        Assert.Same(duplicate, Assert.Single(CommandLibrary.Change(source, [first, other], null)));
        Assert.Equal("常用", first.Group);
    }

    [Fact]
    public void RejectStaleBatchAndInvalidGroupWithoutEditingSource()
    {
        var item = new CommandSpec("Test", "AT");
        var stale = item with { };
        Assert.Throws<InvalidOperationException>(() => CommandLibrary.Change([item], [item, stale], null));
        Assert.Throws<InvalidOperationException>(() => CommandLibrary.Change([item], [], null));
        foreach (var value in new[] { "全部分组", " ", "abc\rdef", new string('A', 49) })
            Assert.Throws<ArgumentException>(() => CommandLibrary.Change([item], [item], value));
        Assert.Equal("常用", item.Group);
    }

    [Fact]
    public void LightAndDarkPalettesRoundTripAndInvalidColorsFallBack()
    {
        string file = Path.GetTempFileName();
        try
        {
            var palette = new AppearanceOptions(0x222222, 0, 0xFF00, 0xFFFFFF, 0xAA00AA);
            LocalFiles.Save(file, palette);
            var read = AppearanceOptions.Load(file);
            Assert.Equal(palette, read);
            Assert.Equal(0u, read.Receive(false));
            Assert.Equal(0xFFFFFFu, read.Receive(true));
            Assert.Equal(0xFF00u, read.Transmit(false));
            Assert.Equal(0xAA00AAu, read.Transmit(true));
            File.WriteAllText(file, "{\"Accent\":16777216}");
            Assert.Equal(new AppearanceOptions(), AppearanceOptions.Load(file));
            File.WriteAllText(file, "{");
            Assert.Equal(new AppearanceOptions(), AppearanceOptions.Load(file));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xFFFFFF)]
    [InlineData(0x777777)]
    [InlineData(0xEB580C)]
    public void AccentKeepsButtonTextAndLinksReadable(int value)
    {
        uint accent = (uint)value;
        double ink = AppearanceOptions.Luminance(AppearanceOptions.OnAccent(accent));
        double fill = AppearanceOptions.Luminance(accent);
        Assert.True((Math.Max(ink, fill) + .05) / (Math.Min(ink, fill) + .05) >= 4.5);
        Assert.True(AppearanceOptions.Luminance(AppearanceOptions.AccentText(accent, true)) >= .33);
        Assert.True(AppearanceOptions.Luminance(AppearanceOptions.AccentText(accent, false)) <= .162);
    }

    [Fact]
    public void PreviousSettingsDefaultToFullDateAndAllowShortOrHiddenTime()
    {
        var style = JsonSerializer.Deserialize<TerminalStyle>("{\"Size\":12,\"Grouped\":false}")!;
        Assert.True(style.FullDate);
        var packet = new TrafficEntry(1, new DateTime(2026, 12, 15, 9, 3, 5, 4), Direction.RX, [65], 1);
        string Render(TerminalStyle options, bool timestamp) =>
            new TerminalText(WireFormat.Text, Charset.Utf8, timestamp, options, null).Append(packet).Text;
        Assert.Equal("2026-12-15 09:03:05.004   ↙ RX   A", Render(style, true));
        Assert.Equal("09:03:05.004   ↙ RX   A", Render(style with { FullDate = false }, true));
        Assert.Equal("↙ RX   A", Render(style, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactAndUnlabelledBodyUseConfiguredDirectionColors(bool labels)
    {
        var style = new TerminalStyle(Labels: labels, Layout: LogLayout.Compact);
        var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, false, style, null);
        var tx = fmt.Append(new(1, DateTime.UnixEpoch, Direction.TX, [65], 1));
        var rx = fmt.Append(new(2, DateTime.UnixEpoch, Direction.RX, [66], 1));
        string rtf = TerminalRtf.Build([tx, rx], style, 0, 0, 0x112233, 0x445566);
        Assert.Contains(@"\red17\green34\blue51;\red68\green85\blue102;", rtf);
        Assert.Contains(@"\cf4 A", rtf);
        Assert.Contains(@"\cf3 B", rtf);
    }
}
