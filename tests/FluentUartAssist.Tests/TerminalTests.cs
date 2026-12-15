using System.IO.Ports;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class TerminalTests
{
    [Theory]
    [InlineData("AT+READ?", LineEnding.CrLf, "41 54 2B 52 45 41 44 3F 0D 0A")]
    [InlineData("你好", LineEnding.None, "E4 BD A0 E5 A5 BD")]
    [InlineData("A", LineEnding.Cr, "41 0D")]
    [InlineData("A", LineEnding.Lf, "41 0A")]
    public void PreviewMatchesEncodedBytes(string text, LineEnding ending, string expected)
    {
        var packet = Packet.Create(text, WireFormat.Text, ending);
        Assert.Null(packet.Error);
        Assert.Equal(expected, Packet.FormatHex(packet.Bytes));
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("FF x0", 4)]
    [InlineData("00 A", 4)]
    public void InvalidHexReportsPositionWithoutPartialSend(string text, int position)
    {
        var packet = Packet.Create(text, WireFormat.Hex, LineEnding.None);
        Assert.Contains($"第 {position} 个", packet.Error);
        Assert.Empty(packet.Bytes);
    }

    [Fact]
    public void BinaryRoundTripIncludesAllByteValues()
    {
        byte[] data = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        var hex = Packet.FormatHex(data).ToLowerInvariant().Replace(" ", "\t\r\n");
        var packet = Packet.Create(hex, WireFormat.Hex, LineEnding.None);
        Assert.Equal(data, packet.Bytes);
        Assert.Equal(data, Packet.Create(Convert.ToHexString(data), WireFormat.Hex, LineEnding.None).Bytes);
    }

    [Fact]
    public void EnforceSizeIncludingLineEnding()
    {
        var input = new string('x', Packet.MaxLength);
        Assert.Empty(Packet.Create("", WireFormat.Text, LineEnding.CrLf).Bytes);
        Assert.Null(Packet.Create(input, WireFormat.Text, LineEnding.None).Error);
        Assert.NotNull(Packet.Create(input, WireFormat.Text, LineEnding.Lf).Error);
    }

    [Fact]
    public void Utf8DecoderCarriesPartialCharactersAcrossReadsAndResetsOnReconnect()
    {
        var log = new TrafficLog();
        log.Append(Direction.RX, [0xe4, 0xbd]);
        log.Append(Direction.TX, "OK"u8);
        log.Append(Direction.RX, [0xa0, 0, 13, 10]);
        log.Append(Direction.RX, [0xe4, 0xbd]);
        log.BeginSession();
        log.Append(Direction.RX, [0xa0]);
        var formatter = new TrafficFormatter(WireFormat.Text);
        var lines = log.Read().Entries.Select(formatter.Format).ToArray();
        Assert.Equal(["", "OK", @"你\x00\r\n", "", "�"], lines);
    }

    [Fact]
    public void RingIsBoundedAndCountersAreIndependentOfClear()
    {
        var log = new TrafficLog(3, 4);
        byte[] input = [1, 2];
        log.Append(Direction.RX, input);
        input[0] = 99;
        var frozen = log.Read();
        log.Append(Direction.TX, [3]);
        log.Append(Direction.RX, [4, 5]);
        Assert.Equal(1, frozen.Entries[0].Bytes[0]);
        Assert.Equal([2L, 3L], log.Read().Entries.Select(e => e.Id));
        Assert.Equal(1, log.State.Evicted);
        log.Append(Direction.TX, [6]);
        log.Append(Direction.RX, [7]);
        Assert.Equal(2, log.State.Evicted);
        Assert.Equal(5, log.State.Rx);
        Assert.Equal(2, log.State.Tx);
        Assert.Equal([4L, 5L], log.Read(after: frozen.State.LastId, limit: 2).Entries.Select(e => e.Id));
        log.Clear();
        Assert.Equal(5, log.State.Rx);
        Assert.Empty(log.Read().Entries);
        log.Append(Direction.TX, [99]);
        log.ResetCounters();
        Assert.Equal(0, log.State.Tx);
        Assert.Equal(0, log.State.Rx);
        Assert.Single(log.Read().Entries);
    }

    [Fact]
    public async Task ExportPreservesRxOnlyOrFormattedDuplex()
    {
        var log = new TrafficLog();
        log.Append(Direction.TX, "AT"u8);
        log.Append(Direction.RX, [0, 1, 255]);
        log.Append(Direction.RX, [13, 10]);
        using var output = new MemoryStream();
        var rows = log.Read().Entries;
        await TrafficLog.ExportAsync(output, rows, WireFormat.Text, true);
        Assert.Equal(new byte[] { 0, 1, 255, 13, 10 }, output.ToArray());
        output.SetLength(0);
        await TrafficLog.ExportAsync(output, rows, WireFormat.Hex, false);
        string text = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("\tTX\t41 54", text);
        Assert.Contains("\tRX\t00 01 FF", text);
    }

    [Fact]
    public void FrameSettingsMapToLabels()
    {
        Assert.Equal("8-N-1", new PortOptions("COM1").Summary);
        Assert.Equal("7-E-2", new PortOptions("COM1", 9600, 7, Parity.Even, StopBits.Two).Summary);
        Assert.Equal("5-O-1.5", new PortOptions("COM1", 9600, 5, Parity.Odd, StopBits.OnePointFive).Summary);
    }
}
