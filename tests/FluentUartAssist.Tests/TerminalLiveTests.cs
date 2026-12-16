using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class TerminalLiveTests
{
    private static TrafficEntry PacketAt(int t, string text, Direction direction = Direction.RX, int session = 1) =>
        new(t, DateTime.UnixEpoch.AddMilliseconds(t), direction, Encoding.UTF8.GetBytes(text), session);

    [Fact]
    public void GroupedHeadingDoesNotBreakLinesOrRepeatBetweenSerialReads()
    {
        var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, true, new(Layout: LogLayout.Grouped), null);
        var data = fmt.Append(PacketAt(10, "ATI\r\n", Direction.TX)).Text +
            fmt.Append(PacketAt(35, "ATI\r")).Text +
            fmt.Append(PacketAt(36, "\n\r\nQue")).Text +
            fmt.Append(PacketAt(41, "ctel\r\n")).Text +
            fmt.Append(PacketAt(67, "EG800AK\r\n\r\nOK\r\n")).Text +
            fmt.Append(PacketAt(999, "READY\r\n")).Text;
        Assert.Equal("1970-01-01 00:00:00.010   ↗ TX\rATI\r1970-01-01 00:00:00.035   ↙ RX\rATI\r\rQuectel\rEG800AK\r\rOK\r1970-01-01 00:00:00.999   ↙ RX\rREADY\r", data);
        Assert.Equal("Quectel", data.Substring(TerminalText.Matches(data, "quectel", false).Single(), 7));
    }

    [Fact]
    public void LongStreamsRepeatHeadingsOnlyAtLineBoundaries()
    {
        var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, false, new(Layout: LogLayout.Grouped), null);
        for (int i = 0; i < 10; i++) fmt.Append(PacketAt(i * 100, "line\r\n"));
        Assert.Equal("↙ RX\rdata", fmt.Append(PacketAt(1000, "data")).Text);
        Assert.Equal("123\r", fmt.Append(PacketAt(1100, "123\r")).Text);
        Assert.Equal("next\r", fmt.Append(PacketAt(1200, "\nnext\r\n")).Text);
    }

    [Fact]
    public void IndependentHeadersForHexAndNewSessions()
    {
        var fmt = new TerminalText(WireFormat.Hex, Charset.Utf8, false, new(Layout: LogLayout.Grouped), null);
        Assert.Equal("↙ RX\r41 54", fmt.Append(PacketAt(1, "AT")).Text);
        Assert.Equal("\r↙ RX\r0D 0A", fmt.Append(PacketAt(2, "\r\n")).Text);
        var txt = new TerminalText(WireFormat.Text, Charset.Utf8, false, new(Layout: LogLayout.Grouped), null);
        txt.Append(PacketAt(1, "OK\r\n"));
        Assert.Equal("↙ RX\rOK", txt.Append(PacketAt(2, "OK", session: 2)).Text);
    }

    [Fact]
    public void HeaderAndBodyColorsPreserveSelectionOffsets()
    {
        var fmt = new TerminalText(WireFormat.Text, Charset.Utf8, true, new(Layout: LogLayout.Grouped), null);
        var first = fmt.Append(PacketAt(101, "AT\r\n", Direction.TX));
        var second = fmt.Append(PacketAt(102, "数值\r\nOK"));
        var tail = fmt.Append(PacketAt(103, "!\r\n"));
        Assert.Equal("数值\rOK", second.Text[second.BodyStart..]);
        Assert.Equal("!\r", tail.Text);
        string rtf = TerminalRtf.Build([first, second, tail], new(Layout: LogLayout.Grouped), 0, 0, 0, 0);
        Assert.Contains(@"\cf4 \b ", rtf);
        Assert.Contains(@"\cf3 \b ", rtf);
        Assert.Contains(@"\li180 \cf3 !", rtf);
        Assert.Equal(5, rtf.Split(@"\par ").Length - 1);
    }

    [Fact]
    public void LiveTailAndFullHistoryStayConsistentAcrossRolloversAndLargeBatches()
    {
        var vm = new TerminalViewModel();
        var rng = new Random(7456);
        string screen = "";
        void Update(bool follow)
        {
            var projected = vm.Project(vm.Refresh()!.Value, follow);
            screen = screen[projected.Removed..] + string.Concat(projected.Added.Select(f => f.Text));
            Assert.Equal(vm.Text[vm.ScreenOffset..], screen);
            Assert.Equal(vm.ScreenLength, screen.Length);
        }
        for (int i = 0; i < 90; i++)
        {
            for (int j = 0; j < 24; j++)
                vm.Log.Append(Direction.RX, Encoding.UTF8.GetBytes($"line {i}.{j} " + new string('z', rng.Next(1, 300)) + "\r\n"));
            Update(i is < 40 or > 52);
        }
        Assert.True(vm.ScreenOffset > 0);
        Assert.InRange(vm.ScreenLength, 1, 32768);
        Assert.Contains("line 89.23", screen);
        var history = vm.ExpandScreen();
        screen = string.Concat(history.Added.Select(f => f.Text));
        Assert.Equal(vm.Text, screen);
        Assert.Equal(0, vm.ScreenOffset);
        vm.Log.Append(Direction.TX, Encoding.ASCII.GetBytes(new string('A', 65536)));
        Update(true);
        Assert.EndsWith(new string('A', 65536), screen);
        for (int i = 0; i < 1800; i++)
            vm.Log.Append(Direction.RX, Encoding.ASCII.GetBytes($"line {i} " + new string('b', 75) + "\r\n"));
        Update(true);
        Assert.EndsWith("line 1799 " + new string('b', 75) + "\r", screen);
        Assert.Equal(3961, vm.Log.State.Count);
        vm.Clear();
        Assert.Equal(0, vm.ScreenLength);
    }

    [Fact]
    public void SwitchingLayoutsKeepsTheSameRecordAndAPartialDocument()
    {
        var vm = new TerminalViewModel();
        for (int i = 0; i < 1500; i++)
            vm.Log.Append(i % 2 == 0 ? Direction.TX : Direction.RX,
                Encoding.UTF8.GetBytes($"报文{i:D4} {new string('a', 210)}\r\nOK\r\n"));
        vm.Project(vm.Refresh()!.Value, true);
        vm.Paused = true;
        var anchor = vm.AnchorAt(vm.Text.IndexOf("报文0731", StringComparison.Ordinal));
        vm.Log.Append(Direction.RX, "queued"u8);
        foreach (var mode in new[] { LogLayout.Grouped, LogLayout.Compact, LogLayout.Grouped })
        {
            vm.Reformat(WireFormat.Text, true, Charset.Utf8, new(Layout: mode), null);
            int target = vm.PositionOf(anchor);
            var screen = string.Concat(vm.WindowAround(target).Added.Select(f => f.Text));
            Assert.Equal(vm.Text.Substring(vm.ScreenOffset, vm.ScreenLength), screen);
            Assert.StartsWith("报文0731", screen[(target - vm.ScreenOffset)..]);
            Assert.True(vm.HasNewerRows);
            Assert.InRange(vm.ScreenLength, 1, 9000);
            Assert.Contains("报文0000", vm.Text);
            Assert.Contains("报文1499", vm.Text);
            Assert.Null(vm.Refresh());
        }
        vm.Paused = false;
        var tail = vm.Project(vm.Refresh()!.Value, true);
        Assert.False(vm.HasNewerRows);
        Assert.EndsWith("queued", string.Concat(tail.Added.Select(f => f.Text)));
    }

    [Fact]
    public void HistoryWindowHandlesFilteredRowsSearchAndEviction()
    {
        var vm = new TerminalViewModel();
        vm.Reformat(WireFormat.Text, false, Charset.Utf8, new(Labels: false), Direction.RX);
        for (int i = 0; i < 1500; i++)
            vm.Log.Append(i % 2 == 0 ? Direction.RX : Direction.TX,
                Encoding.ASCII.GetBytes($"row{i:D4} {new string('x', 60)}\r\n"));
        vm.Project(vm.Refresh()!.Value, true);
        int target = vm.Text.IndexOf("row0700", StringComparison.Ordinal);
        var window = vm.WindowAround(target, 11000);
        string screen = string.Concat(window.Added.Select(f => f.Text));
        Assert.Contains(vm.Text.Substring(target, 11000), screen);
        Assert.True(vm.HasNewerRows);
        Assert.DoesNotContain("row0701", screen);
        for (int i = 0; i < 23; i++)
        {
            for (int j = 0; j < 50; j++) vm.Log.Append(Direction.RX, "new data\r\n"u8);
            var change = vm.Project(vm.Refresh()!.Value, false);
            screen = screen[change.Removed..] + string.Concat(change.Added.Select(f => f.Text));
            Assert.Equal(vm.Text.Substring(vm.ScreenOffset, vm.ScreenLength), screen);
        }
        Assert.False(vm.HasNewerRows);
        Assert.EndsWith("new data\r", screen);
        vm.WindowAround(0);
        Assert.Equal(vm.Text, string.Concat(vm.ExpandScreen().Added.Select(f => f.Text)));
        vm.WindowAround(0);
        vm.Clear();
        Assert.Equal(0, vm.ScreenLength);
        Assert.False(vm.HasNewerRows);
    }

    [Fact]
    public void DisplayNotificationReadsCommittedBytesAndPauseKeepsRawTraffic()
    {
        var vm = new TerminalViewModel { Paused = true };
        var notifications = new List<long>();
        vm.Log.DataAvailable += () => notifications.Add(vm.Log.State.LastId);
        vm.Log.Append(Direction.RX, []);
        vm.Log.Append(Direction.TX, "AT\r\n"u8);
        vm.Log.Append(Direction.RX, "OK\r\n"u8);
        Assert.Equal([1L,2L], notifications);
        Assert.Null(vm.Refresh());
        vm.Paused = false;
        Assert.Equal(2, vm.Refresh()!.Value.Added.Length);
        Assert.Null(vm.Refresh());
        Assert.EndsWith("OK\r", vm.Text);
        vm.Reformat(WireFormat.Text, false, Charset.Utf8, new(Layout: LogLayout.Compact), null);
        Assert.Equal("↗ TX   AT\r↙ RX   OK\r", vm.Text);
        vm.Reformat(WireFormat.Text, false, Charset.Utf8, new(Labels:false), null);
        Assert.Equal("AT\rOK\r", vm.Text);
    }
}
