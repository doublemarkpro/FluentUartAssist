using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class SamplingTests
{
    private static TrafficEntry Entry(long id, string s, int ms = 0, int session = 1) =>
        new(id, DateTime.UnixEpoch.AddMilliseconds(ms), Direction.RX, Encoding.UTF8.GetBytes(s), session);

    [Fact]
    public async Task BundledCsvRoundTripsFromBatchToCaptureAndChart()
    {
        var items = CommandCsv.Read(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "回环示例.csv")));
        Assert.Equal(3, items.Count);
        Assert.All(items, item => Assert.Equal("回环曲线", item.Group));
        var log = new TrafficLog();
        await using var port = await SerialSession.ConnectAsync(new(PortOptions.Local), log);
        using var data = new MemoryStream();
        using var timeout = new CancellationTokenSource(5000);
        await using (LogConsumer.Record(log, data, binary: true))
        {
            await Transfer.BatchAsync(port, items, 1, 0, (_, _) => { }, timeout.Token);
            while (log.State.Rx < log.State.Tx) await Task.Delay(5, timeout.Token);
        }
        Assert.Equal(items.SelectMany(x => x.Build().Bytes), data.ToArray());
        var sampler = new Sampler(new("TEMP", "°C"), new("HUM", "%RH"), Charset.Utf8);
        sampler.Replay(log);
        var rows = sampler.Snapshot();
        Assert.Equal(3, rows.Length);
        Assert.Equal(25.2, rows[1].A);
        Assert.Equal(51.1, rows[1].B);
        Assert.Contains("25.2,51.1,\"TEMP=25.2,HUM=51.1\"", sampler.Csv(rows));
    }

    [Fact]
    public void SplitLinesPreserveSourceAndMissingFields()
    {
        var sampler = new Sampler(new("TEMP", "°C"), new("HUM", "%"), Charset.Utf8);
        sampler.Push(Entry(4, "TEMP=2"));
        sampler.Push(Entry(5, "AT+READ?") with { Direction = Direction.TX });
        sampler.Push(Entry(6, "4.6 C, HUM=5.23e1 %\r\nTEMP: -1.2\nbad\n"));
        var rows = sampler.Snapshot();
        Assert.Equal(3, rows.Length);
        Assert.Equal(24.6, rows[0].A);
        Assert.Equal(52.3, rows[0].B);
        Assert.Equal(4, rows[0].FirstId);
        Assert.Equal(6, rows[0].LastId);
        Assert.Equal(-1.2, rows[1].A);
        Assert.Null(rows[1].B);
        Assert.Null(rows[2].A);
        Assert.Null(rows[2].B);
        Assert.Contains("\"TEMP=24.6 C, HUM=5.23e1 %\"", sampler.Csv(rows));
    }

    [Fact]
    public void ColumnsAndIdleBoundary()
    {
        var sampler = new Sampler(new("#2", ""), new("#3", ""), Charset.Utf8);
        sampler.Push(Entry(1, "a;20;5"));
        sampler.Push(Entry(2, "b,,-7.5", 260));
        sampler.FlushIdle(DateTime.UnixEpoch.AddSeconds(1));
        var rows = sampler.Snapshot();
        Assert.Equal(2, rows.Length);
        Assert.Equal(20, rows[0].A);
        Assert.Equal(5, rows[0].B);
        Assert.Null(rows[1].A);
        Assert.Equal(-7.5, rows[1].B);
    }

    [Fact]
    public void GbkFramesSurviveSplitBytes()
    {
        var sampler = new Sampler(new("温度", ""), new("湿度", ""), Charset.Gbk);
        var data = Charset.Gbk.EncodingFor().GetBytes("温度=21,湿度=56\r\n");
        sampler.Push(Entry(1, "") with { Bytes = data[..1] });
        sampler.Push(Entry(2, "") with { Bytes = data[1..] });
        var row = Assert.Single(sampler.Snapshot());
        Assert.Equal(21, row.A);
        Assert.Equal(56, row.B);
    }

    [Fact]
    public void ReplayRetainsOlderSamplesAndDoesNotDuplicateOnRefresh()
    {
        var log = new TrafficLog();
        var sampler = new Sampler(new("A", ""), new("B", ""), Charset.Utf8);
        for (int i = 0; i < 6_000; i++)
            log.Append(Direction.RX, Encoding.UTF8.GetBytes($"A={i}\n"));
        sampler.Replay(log);
        sampler.Replay(log);
        Assert.Equal(6_000, sampler.Count);
        Assert.Equal(0, sampler.Snapshot()[0].A);
        for (int i = 6_000; i < Sampler.Capacity + 2; i++)
            log.Append(Direction.RX, Encoding.UTF8.GetBytes($"A={i}\n"));
        sampler.Replay(log);
        var samples = sampler.Snapshot();
        Assert.Equal(Sampler.Capacity, samples.Length);
        Assert.Equal(2, samples[0].A);
        Assert.Equal(Sampler.Capacity + 1, samples[^1].A);
        Assert.Equal(0, sampler.MissedBlocks);
    }

    [Fact]
    public void ReplayDistinguishesEvictionFromClearing()
    {
        var log = new TrafficLog(capacity: 2);
        log.Append(Direction.RX, "A=1\n"u8);
        log.Clear();
        for (int i = 0; i < 3; i++) log.Append(Direction.RX, "B=2\n"u8);
        var sampler = new Sampler(new("A", ""), new("B", ""), Charset.Utf8);
        sampler.Replay(log);
        Assert.Equal(1, sampler.MissedBlocks);
        Assert.Equal(2, sampler.Count);
    }

    [Fact]
    public void RejectInvalidFloodAndRecover()
    {
        var sampler = new Sampler(new("a", ""), new("b", ""), Charset.Utf8);
        sampler.Push(Entry(1, new string('0', 9000) + "\nA=1,B=2\n"));
        Assert.Equal(1, sampler.Oversized);
        Assert.Equal(1, Assert.Single(sampler.Snapshot()).A);
        Assert.Throws<ArgumentException>(() => new Sampler(new("#0", ""), new("#2", ""), Charset.Utf8));
    }
}
