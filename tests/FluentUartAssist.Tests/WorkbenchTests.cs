using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class WorkbenchTests
{
    [Fact]
    public async Task MixedTablesCanBeWatchedTogetherWithoutConfusingOffsets()
    {
        var config = DeviceTemplate.WorkbenchDemo();
        config.Validate();
        var bus = new DemoModbusClient();
        var rows = new List<WatchRow>();
        foreach (var p in config.Groups)
        {
            var data = await bus.ExecuteAsync(p.Read(ModbusMode.Rtu), 1000, default);
            rows.AddRange(WatchRow.Read(p, rows.Count, data, DateTime.Now, false));
        }
        Assert.Equal(4, rows.Count);
        Assert.Equal("25.5 °C", rows[0].Value);
        Assert.Equal("12 V", rows[2].Value);
        Assert.Equal("1", rows[3].Value);
        Assert.Equal("未参与轮询", WatchRow.Read(config.Groups[0] with { Enabled=false }, 0, null, null, false).Single().Status);
        Assert.Equal("失败 · 上次值", WatchRow.Read(config.Groups[0], 0, new byte[6], DateTime.Now, true).Single().Status);
    }

    [Fact]
    public void TemplatePersistsWatchSelectionAndAcceptsOlderFiles()
    {
        string path = Path.GetTempFileName();
        try
        {
            DeviceTemplate.WorkbenchDemo().Save(path);
            Assert.Equal(4, DeviceTemplate.Load(path).Groups.SelectMany(g => g.Fields).Count(f => f.Watched));
            new DeviceTemplate(1, [PollGroup.Demo()]).Save(path);
            Assert.DoesNotContain("Watched", File.ReadAllText(path));
            Assert.All(DeviceTemplate.Load(path).Groups.Single().Fields, f => Assert.False(f.Watched));
        }
        finally { File.Delete(path); }
    }
}
