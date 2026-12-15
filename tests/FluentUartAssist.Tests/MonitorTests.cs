using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class MonitorTests
{
    [Fact]
    public void SlowRequestsDoNotStarveNextGroupOrQueueMissedReads()
    {
        var clock = new PollSchedule([50, 250]);
        Assert.Equal((0, 0), clock.Take(0));
        Assert.Equal((1, 0), clock.Take(80));
        Assert.Equal((0, 0), clock.Take(600));
        Assert.Equal((1, 0), clock.Take(610));
        Assert.Equal((0, 30), clock.Take(620));
        Assert.Throws<ArgumentException>(() => new PollSchedule([]));
    }

    [Fact]
    public void AlarmsOnlyOnTransitionsAndTrendIsBounded()
    {
        var monitor = new PollMonitor();
        var f = new PayloadField { Low = 10, High = 20 };
        for (int i = 0; i < 700; i++) monitor.Append(DateTime.Now, [f.Decode([0,1])]);
        Assert.Single(monitor.Events);
        Assert.Equal(1, monitor.Alarms);
        Assert.Equal(600, monitor.Trend(f.Name).Length);
        monitor.Append(DateTime.Now, [f.Decode([0,11])]);
        Assert.Equal(0, monitor.Alarms);
        Assert.Contains("恢复", monitor.Events.First());
    }

    [Fact]
    public async Task RecorderDrainsPendingRowsAndEscapesText()
    {
        string path = Path.GetTempFileName();
        try
        {
            var group = new PollGroup { Name = "组,B", Fields = [new() { Name = "=123", Type = ValueTypeCode.ASCII }] };
            await using (var csv = new PollCsv(path))
            {
                csv.Append(DateTime.Now, group, [0x2B,0x41]);
                csv.Append(DateTime.Now, group, null, "响应超时");
            }
            var rows = File.ReadAllLines(path);
            Assert.Equal(3, rows.Length);
            Assert.Contains("\"组,B\"", rows[1]);
            Assert.Contains("'=123", rows[1]);
            Assert.Contains("'+A", rows[1]);
            Assert.Contains("响应超时", rows[2]);
        }
        finally { File.Delete(path); }
    }
}
