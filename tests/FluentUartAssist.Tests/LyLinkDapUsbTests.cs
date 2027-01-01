using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

// All tests use an in-memory bulk transport. No PnP calls or real USB handles are involved.
public sealed class LyLinkDapUsbTests
{
    private const string Serial = "AB123456";
    private const string Child = @"USB\VID_CAFE&PID_4011&MI_00\7&12345678&0&0000";
    private static byte[] Standard(byte[] request) => request switch
    {
        [0, 3] => [0, 9, .. "AB123456\0"u8],
        [0, 2] => [0, 10, .. "CMSIS-DAP\0"u8],
        [0, 0xff] => [0, 2, 0, 2],
        [0, 9] => [0, 7, .. "1.4.93\0"u8],
        _ => throw new InvalidOperationException("Unexpected packet " + Convert.ToHexString(request))
    };

    private sealed class Probe : LyLinkDapUsb.IPipes
    {
        public readonly List<byte[]> Writes = [];
        public readonly List<int> ReadSizes = [];
        public Func<byte[], byte[]> Reply = Standard;
        public bool ShortWrite;
        public int Closed;
        public string? Parent;

        public LyLinkDapUsb Connect(string serial = Serial, int timeoutMs = 3000) =>
            LyLinkDapUsb.Connect(serial, timeoutMs, parent => { Parent = parent; return this; });

        public int Write(byte[] request, int timeoutMs)
        {
            Assert.Equal(0, Closed);
            Assert.Equal(3000, timeoutMs);
            Writes.Add(request);
            return ShortWrite ? request.Length - 1 : request.Length;
        }

        public int Read(byte[] buffer, int timeoutMs)
        {
            Assert.Equal(0, Closed);
            Assert.InRange(timeoutMs, 1, 3000);
            ReadSizes.Add(buffer.Length);
            var bytes = Reply(Writes[^1]);
            bytes.AsSpan(0, Math.Min(buffer.Length, bytes.Length)).CopyTo(buffer);
            return bytes.Length;
        }

        public void Dispose() => Closed++;
    }

    [Fact]
    public void MatchesOnlyTheWinUsbDapFunctionOfTheLyLinkCompositeDevice()
    {
        static bool Match(string id, string driver = "WINUSB", string name = "CMSIS-DAP v2") =>
            LyLinkDapUsb.IsDapInterface(id, driver, name);
        Assert.True(Match(Child.ToLowerInvariant()));
        Assert.False(Match(Child, driver: "HidUsb"));
        Assert.False(Match(Child, name: "Control HID"));
        Assert.False(Match(Child.Replace("CAFE", "DEAD")));
        Assert.False(Match(Child.Replace("4011", "4012")));
        foreach (var number in new[] { "01", "03", "04", "000" })
            Assert.False(Match(Child.Replace("MI_00", "MI_" + number)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("ABC\\123")]
    [InlineData("ABC\0DEF")]
    [InlineData("7&12345678&0&0000")]
    public void InvalidSerialNumbersNeverReachEnumeration(string serial)
    {
        var probe = new Probe();
        Assert.Throws<ArgumentException>(() => probe.Connect(serial));
        Assert.Null(probe.Parent);
    }

    [Fact]
    public void InvalidTimeoutNeverOpensAPipe()
    {
        var probe = new Probe();
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.Connect(timeoutMs: 0));
        Assert.Null(probe.Parent);
    }

    [Fact]
    public void OpensByPhysicalSerialAndQueriesOnlyDapInfoBeforeTheCallerUsesTheSession()
    {
        var probe = new Probe();
        var dap = probe.Connect();
        Assert.Equal(@"USB\VID_CAFE&PID_4011\AB123456", probe.Parent);
        Assert.Equal(Serial, dap.Serial);
        Assert.Equal("CMSIS-DAP", dap.Product);
        Assert.Equal("1.4.93", dap.Firmware);
        Assert.Equal(512, dap.PacketSize);
        Assert.Equal(new byte[] { 3, 2, 0xff, 9 }, probe.Writes.Select(p => p[1]));
        Assert.All(probe.Writes, p => Assert.True(p is [0, _]));
        dap.Dispose();
        dap.Dispose();
        Assert.Equal(1, probe.Closed);
        Assert.Throws<ObjectDisposedException>(() => dap.Exchange([0, 2]));
    }

    [Fact]
    public void WrongSerialClosesImmediatelyBeforeAnyFurtherCommands()
    {
        var probe = new Probe();
        Assert.Throws<IOException>(() => probe.Connect("AB123457"));
        Assert.Equal(new byte[] { 0, 3 }, Assert.Single(probe.Writes));
        Assert.Equal(1, probe.Closed);
    }

    [Fact]
    public void RejectsUnexpectedProductAndIncompleteIdentityRepliesAndReleasesEachHandle()
    {
        foreach (byte[] response in new byte[][] { [0, 0], [0], [0, 7, 65], [0, 3, 65, 66, 67], [1, 0] })
        {
            var probe = new Probe { Reply = p => p[1] == 2 ? response : Standard(p) };
            var error = Record.Exception(() => probe.Connect());
            Assert.True(error is IOException or InvalidDataException);
            Assert.Equal(1, probe.Closed);
        }
    }

    [Fact]
    public void EnforcesNegotiatedPacketSizeAndAcceptsMissingOptionalFirmware()
    {
        var probe = new Probe
        {
            Reply = p => p[1] switch
            {
                0xff => [0, 2, 64, 0],
                9 => [0, 0],
                _ => Standard(p)
            }
        };
        using var dap = probe.Connect();
        Assert.Equal(64, dap.PacketSize);
        Assert.Empty(dap.Firmware);
        Assert.Equal(64, probe.ReadSizes[^1]);
        int before = probe.Writes.Count;
        Assert.Throws<ArgumentOutOfRangeException>(() => dap.Exchange([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => dap.Exchange(new byte[65]));
        Assert.Equal(before, probe.Writes.Count);
        Assert.Equal(0, probe.Closed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    [InlineData(513)]
    [InlineData(65535)]
    public void InvalidPacketLimitsAbortTheHandshake(int size)
    {
        var probe = new Probe { Reply = p => p[1] == 0xff ? [0, 2, (byte)size, (byte)(size >> 8)] : Standard(p) };
        Assert.Throws<InvalidDataException>(() => probe.Connect());
        Assert.Equal(1, probe.Closed);
    }

    [Fact]
    public void ShortAndFullLengthResponsesAreReturnedWithoutPaddingOrTruncation()
    {
        var probe = new Probe();
        using var dap = probe.Connect();
        byte[] request = [0, 0xfe];
        byte[] answer = [0, 1, 4];
        probe.Reply = _ => answer;
        Assert.Equal(answer, dap.Exchange(request));
        Assert.Equal(request, probe.Writes[^1]);
        var full = Enumerable.Range(0, 512).Select(i => (byte)i).ToArray();
        probe.Reply = _ => full;
        Assert.Equal(full, dap.Exchange(full));
        Assert.Equal(full, probe.Writes[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => dap.Exchange(new byte[513]));
    }

    [Fact]
    public void EmptyOversizeOrUnrelatedResponseEndsSession()
    {
        foreach (byte[] response in new byte[][] { [], new byte[513], [1, 0] })
        {
            var probe = new Probe();
            using var dap = probe.Connect();
            probe.Reply = _ => response;
            Assert.Throws<InvalidDataException>(() => dap.Exchange([0, 2]));
            Assert.Equal(1, probe.Closed);
            Assert.Throws<ObjectDisposedException>(() => dap.Exchange([0, 3]));
        }
    }

    [Fact]
    public void ShortWriteAndTimeoutNeverRetryOrConsumeALateReply()
    {
        var probe = new Probe();
        using var dap = probe.Connect();
        probe.ShortWrite = true;
        Assert.Throws<IOException>(() => dap.Exchange([0, 2]));
        Assert.Equal(4, probe.ReadSizes.Count);
        Assert.Equal(1, probe.Closed);

        var stalled = new Probe();
        using var other = stalled.Connect();
        stalled.Reply = _ => throw new TimeoutException();
        Assert.Throws<TimeoutException>(() => other.Exchange([0, 2]));
        Assert.Throws<ObjectDisposedException>(() => other.Exchange([0, 3]));
        Assert.Equal(5, stalled.Writes.Count);
        Assert.Equal(1, stalled.Closed);
    }
}
