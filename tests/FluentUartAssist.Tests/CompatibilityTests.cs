using System.IO.Ports;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class CompatibilityTests
{
    [Fact]
    public void GbkSupportsSplitCharactersAndRejectsUnrepresentableText()
    {
        var packet = Packet.Create("你好", WireFormat.Text, LineEnding.None, Charset.Gbk);
        Assert.Equal("C4 E3 BA C3", Packet.FormatHex(packet.Bytes));
        Assert.NotNull(Packet.Create("😀", WireFormat.Text, LineEnding.None, Charset.Gbk).Error);
        var log = new TrafficLog();
        log.Append(Direction.RX, [0xC4]);
        log.Append(Direction.RX, [0xE3, 0xBA, 0xC3]);
        var fmt = new TrafficFormatter(WireFormat.Text, Charset.Gbk);
        Assert.Equal("你好", string.Concat(log.Read().Entries.Select(fmt.Format)));
    }

    [Fact]
    public void PreferencesRoundTripAndRecoverFromCorruption()
    {
        string path = Path.GetTempFileName();
        try
        {
            var saved = new Preferences { Port = new("COM42", 456000, 7, Parity.Even), Receive = Charset.Gbk, HexView = true };
            LocalFiles.Save(path, saved);
            Assert.Equal(saved, Preferences.Load(path));
            File.WriteAllText(path, "{broken");
            Assert.Equal(new Preferences(), Preferences.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(Handshake.None, true)]
    [InlineData(Handshake.RequestToSend, false)]
    [InlineData(Handshake.RequestToSendXOnXOff, false)]
    public async Task HardwareFlowOwnsRts(Handshake flow, bool canSet)
    {
        await using var session = await SerialSession.ConnectAsync(new("TEST", Handshake: flow), new(), () => new LinesDevice());
        await session.ChangeLineAsync(true, true);
        Assert.True(session.Lines!.Dtr);
        Assert.True(session.Lines.Cts);
        Assert.False(session.Lines.Dsr);
        if (canSet) await session.ChangeLineAsync(false, true);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => session.ChangeLineAsync(false, true));
        Assert.Equal(canSet, session.Lines.Rts);
    }

    private sealed class LinesDevice : ISerialDevice
    {
        private LineState _state = new(false, false, true, false);
        public void Open() { }
        public void Dispose() { }
        public int ReadAvailable(byte[] bytes) => 0;
        public void Write(byte[] bytes) { }
        public void SetLine(bool dtr, bool enabled) =>
            _state = dtr ? _state with { Dtr = enabled } : _state with { Rts = enabled };
        public LineState ReadLines() => _state;
    }
}
