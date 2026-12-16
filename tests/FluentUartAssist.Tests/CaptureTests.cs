using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class CaptureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("串口日志 ");

    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void PresetsSurviveRestartAndDefaultToManualForOlderSessions()
    {
        var file = Path.Combine(_dir.FullName, "settings.json");
        File.WriteAllText(file, """{"SessionName":"test"}""");
        var prefs = Preferences.Load(file);
        Assert.Equal("test", prefs.SessionName);
        Assert.Equal("", prefs.CaptureFolder);
        Assert.Equal(CaptureFormat.Text, prefs.CaptureMode);
        prefs = prefs with { CaptureFolder = _dir.FullName, CaptureMode = CaptureFormat.Hex };
        LocalFiles.Save(file, prefs);
        Assert.Equal(prefs, Preferences.Load(file));
        LocalFiles.Save(file, prefs with { CaptureFolder = "relative", CaptureMode = (CaptureFormat)33 });
        var reset = Preferences.Load(file);
        Assert.Equal("", reset.CaptureFolder);
        Assert.Equal(CaptureFormat.Text, reset.CaptureMode);
        Assert.Equal("test", reset.SessionName);
    }

    [Fact]
    public void StartsAtSameTimeNeverOverwriteAnotherLog()
    {
        var start = new DateTime(2026, 12, 17, 12, 15, 16, 100);
        FileStream Create(CaptureFormat format) => CaptureFile.Create(_dir.FullName, 2, "COM13", start, format);
        string original = Path.Combine(_dir.FullName, "UART-2-COM13-20261217-121516-100.txt");
        File.WriteAllText(original, "untouched");
        using var a = Create(CaptureFormat.Hex);
        using var b = Create(CaptureFormat.Text);
        using var c = Create(CaptureFormat.RawRx);
        Assert.NotEqual(a.Name, b.Name);
        Assert.Equal(".txt", Path.GetExtension(b.Name));
        Assert.Equal(".bin", Path.GetExtension(c.Name));
        Assert.Equal("untouched", File.ReadAllText(original));
        Assert.Equal(4, _dir.GetFiles().Length);
    }

    [Fact]
    public void MissingDestinationDoesNotFallBackToAnotherFolder()
    {
        var missing = Path.Combine(_dir.FullName, "missing");
        Assert.Throws<DirectoryNotFoundException>(() =>
            CaptureFile.Create(missing, 1, "COM1", DateTime.Now, CaptureFormat.Hex));
        Assert.Empty(_dir.GetFileSystemInfos());
    }

    [Fact]
    public async Task LiveTextKeepsSplitCharactersAndUsesBothEncodings()
    {
        var log = new TrafficLog(1);
        log.Append(Direction.RX, "before"u8);
        var stream = CaptureFile.Create(_dir.FullName, 1, PortOptions.Local, DateTime.Now, CaptureFormat.Text);
        string path = stream.Name;
        var record = LogConsumer.Record(log, Task.FromResult(stream), CaptureFormat.Text, Charset.Utf8, Charset.Gbk);
        await using (record)
        {
            var input = "收到\r\n"u8.ToArray();
            log.Append(Direction.RX, input.AsSpan(0, 1));
            log.Append(Direction.TX, Charset.Gbk.EncodingFor().GetBytes("查询"));
            log.Clear();
            log.Append(Direction.RX, input.AsSpan(1));
            using var timeout = new CancellationTokenSource(3000);
            using var live = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(live, Encoding.UTF8);
            string text = "";
            while (!text.Contains("收到"))
            {
                await Task.Delay(10, timeout.Token);
                text += await reader.ReadToEndAsync(timeout.Token);
            }
            Assert.Contains("\tTX\t查询\r\n", text);
            Assert.Contains("\tRX\t收到\\r\\n\r\n", text);
            Assert.DoesNotContain("�", text);
            log.Append(Direction.TX, "last"u8);
        }
        log.Append(Direction.RX, "after"u8);
        Assert.Null(record.Failure);
        var lines = File.ReadAllLines(path);
        Assert.Equal(4, lines.Length);
        Assert.EndsWith("\tTX\tlast", lines[^1]);
    }

    [Fact]
    public async Task HexCapturesAllBytesAndDirectionsInOrderOnStop()
    {
        var log = new TrafficLog(1);
        var output = new MemoryStream();
        var record = LogConsumer.Record(log, Task.FromResult(output), CaptureFormat.Hex);
        log.Append(Direction.TX, [0x00, 0xff]);
        for (int i = 0; i < 1000; i++) log.Append(Direction.RX, [0x0d, 0x0a]);
        await record.DisposeAsync();
        Assert.Null(record.Failure);
        Assert.Equal(2002, record.ReceivedBytes);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1001, lines.Length);
        Assert.EndsWith("\tTX\t00 FF", lines[0]);
        Assert.All(lines.Skip(1), line => Assert.EndsWith("\tRX\t0D 0A", line));
    }

    [Fact]
    public async Task StopWhileOpeningDrainsOnlyTheRequestedInterval()
    {
        var log = new TrafficLog(1);
        var opening = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var record = LogConsumer.Record(log, opening.Task, CaptureFormat.Hex);
        log.Append(Direction.TX, [1]);
        log.Append(Direction.RX, [2]);
        var stopping = record.DisposeAsync().AsTask();
        log.Append(Direction.RX, [3]);
        var file = new MemoryStream();
        opening.SetResult(file);
        await stopping.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(record.Failure);
        var text = Encoding.UTF8.GetString(file.ToArray());
        Assert.Contains("\tTX\t01\r\n", text);
        Assert.EndsWith("\tRX\t02\r\n", text);
        Assert.False(file.CanWrite);
    }
}
