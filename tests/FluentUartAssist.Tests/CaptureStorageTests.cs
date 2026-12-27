using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class CaptureStorageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fb-retention-").FullName;
    private const string Power = "Power-20261225-072623-203-CH1-240bb821c80746c4b21cba6742a8d59a.dlog";
    private const string Elog = "<dlog source=\"FluentBench ELOG\"><frame><tint>0.00512</tint><sense_minmax>1</sense_minmax></frame>" +
        "<channel id=\"1\"><sense_volt>0</sense_volt><sense_curr>1</sense_curr></channel></dlog>\n" +
        "\0\0\0\0\0\0\0\0" + "0123456789ab";
    private readonly DateTime _now = DateTime.UtcNow.Date;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Record(int index, string result, int days = 40, int size = 256)
    {
        string id = $"Logic-20261225-082323-122-{index:x6}";
        string prefix = Path.Combine(_dir, id);
        File.WriteAllBytes(prefix + "-00001.dsl", new byte[size]);
        File.WriteAllText(prefix + ".txt", "采样率 500000 Hz · 通道 0\n文件\t首样点\t样点数\t段内触发点\n" +
            $"{id}-00001.dsl\t0\t1024\t-\n{result}");
        foreach (string path in Directory.GetFiles(_dir, id + "*")) File.SetLastWriteTimeUtc(path, _now.AddDays(-days));
        return prefix;
    }

    [Fact]
    public void DefaultsAreOffAndCorruptOrIncompletePreferencesNeverArmCleanup()
    {
        string file = Path.Combine(_dir, "settings.json");
        Assert.False(new Preferences().Retention.Enabled);
        foreach (var text in new[] { "{}", "{\"Retention\":null}", "{\"Retention\":{\"Days\":0,\"LogicFolder\":\".\"}}" })
        {
            File.WriteAllText(file, text);
            Assert.False(Preferences.Load(file).Retention.Enabled);
        }
        foreach (int bad in new[] { -1, 0, 3651 })
        {
            LocalFiles.Save(file, new Preferences { Retention = new(bad, _dir) });
            Assert.False(Preferences.Load(file).Retention.Enabled);
        }
        var expected = new CaptureRetention(17, _dir);
        LocalFiles.Save(file, new Preferences { Retention = expected });
        Assert.Equal(expected, Preferences.Load(file).Retention);
        Assert.True(expected.Enabled);
    }

    [Fact]
    public void CutoffUsesNewestMemberAndSkipsInterruptedOrIncompleteLogs()
    {
        const string success = "已完成 · 已接收 1024 · 已保存 1 段";
        string keep = Record(1, success);
        File.SetLastWriteTimeUtc(keep + "-00001.dsl", _now.AddDays(-3));
        string stopped = Record(2, "手动停止 · 已接收 1024 · 已保存 1 段", 17);
        Record(3, "未完成 · 队列已满 · 已接收 1200 · 已保存 1 段");
        Record(4, "记录失败 · 设备中断 · 已接收 1200 · 已保存 1 段");
        Record(5, "");
        Record(6, "已完成 · 已接收 2048 · 已保存 2 段");
        var broken = Record(7, success);
        File.Delete(broken + "-00001.dsl");
        var entries = CaptureEntry.Scan(_dir, "");
        Assert.Equal(7, entries.Length);
        Assert.Equal(5, entries.Count(e => e.Interrupted));
        Assert.DoesNotContain(entries, e => new CaptureRetention().Includes(e, _now));
        var rule = new CaptureRetention(17, _dir);
        var expired = Assert.Single(entries, e => rule.Includes(e, _now));
        Assert.Equal(stopped + ".txt", expired.PathName);
        Assert.False(new CaptureRetention(17, "", _dir).Includes(expired, _now));
        Assert.False(new CaptureRetention(17, Path.Combine(_dir, "another")).Includes(expired, _now));
        Assert.False(rule.Includes(expired, _now.AddSeconds(-1)));
    }

    [Fact]
    public void FiltersCombineAndResultsAreOrderedByActualSizeAndLastWrite()
    {
        Record(1, "", 1, 2048);
        Record(2, "", 40, 1024);
        Record(3, "", 30, 512);
        var entries = CaptureEntry.Scan(_dir, "");
        var past = CaptureEntry.Filter(entries, CaptureFilter.Interrupted, _now.AddDays(-7), 1000, CaptureSort.Largest);
        Assert.EndsWith("000002.txt", Assert.Single(past).PathName);
        Assert.Empty(CaptureEntry.Filter(entries, CaptureFilter.Power, null, 0, CaptureSort.Latest));
        Assert.EndsWith("000001.txt", CaptureEntry.Filter(entries, CaptureFilter.Logic, null, 0, CaptureSort.Largest)[0].PathName);
        Assert.EndsWith("000003.txt", CaptureEntry.Filter(entries, CaptureFilter.All, null, 0, CaptureSort.Smallest)[0].PathName);
        Assert.EndsWith("000002.txt", CaptureEntry.Filter(entries, CaptureFilter.All, null, 0, CaptureSort.Oldest)[0].PathName);
        Assert.Throws<OperationCanceledException>(() => CaptureEntry.Scan(_dir, _dir, new CancellationToken(true)));
    }

    [Fact]
    public void PartialPowerHeaderOrSampleIsVisibleButNeverAutomaticallyRemoved()
    {
        foreach (var text in new[] { Elog[..50], Elog[..^12], Elog[..^1], Elog + "incomplete" })
        {
            var path = Path.Combine(_dir, Power);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, _now.AddDays(-40));
            var entry = Assert.Single(CaptureEntry.Scan("", _dir));
            Assert.True(entry.Interrupted);
            Assert.False(new CaptureRetention(1, "", _dir).Includes(entry, _now));
        }
    }

    [Fact]
    public void PowerRequiresGeneratedNameAndSourceAndRechecksSnapshotAndLocks()
    {
        string log = Path.Combine(_dir, Power);
        string exported = Path.Combine(_dir, "export.dlog");
        File.WriteAllText(exported, Elog);
        File.WriteAllText(log, "<dlog><frame>");
        Assert.Empty(CaptureEntry.Scan("", _dir));
        File.WriteAllText(log, Elog);
        File.SetLastWriteTimeUtc(log, _now.AddDays(-41));
        var entry = Assert.Single(CaptureEntry.Scan(_dir, _dir));
        Assert.True(entry.Contains(log));
        Assert.False(entry.Contains(exported));
        Assert.True(new CaptureRetention(30, "", _dir).Includes(entry, _now));
        using (File.OpenRead(log)) Assert.Throws<IOException>(entry.Delete);
        File.AppendAllText(log, "new data");
        Assert.Throws<IOException>(entry.Delete);
        Assert.True(File.Exists(log));
        Assert.Single(CaptureEntry.Scan("", _dir)).Delete();
        Assert.False(File.Exists(log));
        Assert.True(File.Exists(exported));
    }
}
