using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class SessionGroupTests
{
    [Fact]
    public void ClosingOneWindowReusesOnlyItsSlotAndPreservesOrder()
    {
        var group = new SessionGroup<object>();
        object first = new(), second = new(), last = new(), next = new();
        Assert.Equal(1, group.Add(first));
        Assert.Equal(2, group.Add(second));
        Assert.Equal(3, group.Add(last));
        Assert.Throws<InvalidOperationException>(() => group.Add(second));
        group.Remove(second);
        Assert.Equal(2, group.Add(next));
        Assert.Equal([first, next, last], group.Members.ToArray());
        group.Remove(second);
        Assert.Equal(3, group.Count);
        Assert.False(group.TryReserve(second, "COM5"));
    }

    [Fact]
    public void PendingOpenIsExclusiveAndReleaseIsOwnerSpecific()
    {
        var group = new SessionGroup<object>();
        object a = new(), b = new();
        group.Add(a);
        group.Add(b);
        Assert.True(group.TryReserve(a, "COM11"));
        Assert.Same(a, group.Owner("com11"));
        Assert.False(group.TryReserve(b, "com11"));
        Assert.False(group.TryReserve(a, "COM2"));
        group.Release(b);
        Assert.Same(a, group.Owner("COM11"));
        Assert.True(group.TryReserve(b, "COM2"));
        group.Release(a);
        Assert.Null(group.Owner("COM11"));
        Assert.Same(b, group.Owner("COM2"));
        Assert.True(group.TryReserve(a, "COM11"));
        group.Remove(b);
        Assert.Null(group.Owner("COM2"));
        Assert.Same(a, group.Owner("COM11"));
    }

    [Fact]
    public void LocalLoopsAreIndependentAndDoNotOwnPhysicalPorts()
    {
        var group = new SessionGroup<object>();
        object a = new(), b = new();
        group.Add(a);
        group.Add(b);
        Assert.True(group.TryReserve(a, PortOptions.Local));
        Assert.True(group.TryReserve(b, PortOptions.Local));
        Assert.Null(group.Owner(PortOptions.Local));
        Assert.False(group.TryReserve(b, "COM8"));
        group.Release(b);
        Assert.True(group.TryReserve(b, "COM8"));
        group.Remove(a);
        Assert.Same(b, group.Owner("COM8"));
    }

    [Fact]
    public void SeparateProfilesKeepLegacySettingsAndPersistDifferentOptions()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string PathFor(int slot) => Path.Combine(directory.FullName, SessionGroup<object>.SettingsFile(slot));
            Assert.Equal(Path.Combine(directory.FullName, "settings.json"), PathFor(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => PathFor(0));
            File.WriteAllText(PathFor(1), """{"Port":{"PortName":"COM3","BaudRate":57600},"Theme":1}""");
            var primary = Preferences.Load(PathFor(1));
            Assert.Equal("", primary.SessionName);
            Assert.Equal("COM3", primary.Port.PortName);
            Assert.Equal(57600, primary.Port.BaudRate);
            var other = new Preferences { Port = new("COM42", 460800), Receive = Charset.Gbk,
                SessionName = "传感器 B", HexView = true, Theme = 2 };
            LocalFiles.Save(PathFor(2), other);
            Assert.Equal(other, Preferences.Load(PathFor(2)));
            Assert.Equal(primary, Preferences.Load(PathFor(1)));
            LocalFiles.Save(PathFor(1), primary with { Timestamp = false });
            Assert.Equal(other, Preferences.Load(PathFor(2)));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bad\nname")]
    [InlineData("1234567890123456789012345")]
    public void UnusableNamesFallBackWithoutLosingPortSettings(string? name)
    {
        string path = Path.GetTempFileName();
        try
        {
            LocalFiles.Save(path, new Preferences { SessionName = name!, Port = new("COM5") });
            var saved = Preferences.Load(path);
            Assert.Equal("", saved.SessionName);
            Assert.Equal("COM5", saved.Port.PortName);
        }
        finally { File.Delete(path); }
    }

    private static async Task WaitForRx(TrafficLog log, long count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (log.State.Rx < count) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task ParallelQueuesAndCapturesStaySeparateWhileOneWindowIsPaused()
    {
        var a = new TerminalViewModel { Paused = true };
        var b = new TerminalViewModel();
        await using var left = await SerialSession.ConnectAsync(new(PortOptions.Local), a.Log);
        await using var right = await SerialSession.ConnectAsync(new(PortOptions.Local), b.Log);
        using var leftFile = new MemoryStream();
        using var rightFile = new MemoryStream();
        byte[] x = Enumerable.Repeat((byte)'X', 131072).ToArray();
        byte[] y = Enumerable.Repeat((byte)'Y', 65536).ToArray();
        await using (var leftRecord = LogConsumer.Record(a.Log, leftFile, true))
        await using (var rightRecord = LogConsumer.Record(b.Log, rightFile, true))
        {
            await Task.WhenAll(
                Transfer.FileAsync(left, new MemoryStream(x), 4096, 0, (_, _) => { }, default),
                Transfer.FileAsync(right, new MemoryStream(y), 1024, 0, (_, _) => { }, default));
            await Task.WhenAll(WaitForRx(a.Log, x.Length), WaitForRx(b.Log, y.Length));
        }
        Assert.True(x.SequenceEqual(leftFile.ToArray()));
        Assert.True(y.SequenceEqual(rightFile.ToArray()));
        Assert.Null(a.Refresh());
        Assert.NotNull(b.Refresh());
        Assert.DoesNotContain("XXXX", b.Text);
        Assert.Contains("YYYY", b.Text);
        a.Log.ResetCounters();
        a.Clear();
        Assert.Equal(0, a.Log.State.Rx);
        Assert.Equal(y.Length, b.Log.State.Rx);
        Assert.Equal(y.Length, b.Log.State.Tx);
    }

    [Fact]
    public async Task ClosingOneLoopDoesNotStopTheOtherOrLeakReplies()
    {
        var a = new TrafficLog();
        var b = new TrafficLog();
        await using var right = await SerialSession.ConnectAsync(new(PortOptions.Local), b);
        await using (var left = await SerialSession.ConnectAsync(new(PortOptions.Local), a))
        await using (var reply = LogConsumer.Reply(a, left, [new("应答", "PONG", Trigger: "PING")]))
        {
            await Task.WhenAll(left.SendAsync("PING"u8.ToArray()), right.SendAsync("PING"u8.ToArray()));
            await Task.WhenAll(WaitForRx(a, 8), WaitForRx(b, 4));
            Assert.Equal(8, a.State.Tx);
            Assert.Equal(4, b.State.Tx);
        }
        await right.SendAsync("OK"u8.ToArray());
        await WaitForRx(b, 6);
        Assert.Equal(6, b.State.Tx);
        Assert.Equal(8, a.State.Rx);
        Assert.False(right.Completion.IsCompleted);
    }
}
