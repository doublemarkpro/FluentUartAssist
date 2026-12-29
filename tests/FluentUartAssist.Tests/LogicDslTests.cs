using System.IO.Compression;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LogicDslTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fb-dsl-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private string FileAt(string name) => Path.Combine(_dir, name);

    [Theory]
    [InlineData(0, 188)]
    [InlineData(1, 65)]
    [InlineData(17, 18)]
    [InlineData(17, 112)]
    [InlineData(18, 147)]
    [InlineData(63, 129)]
    public void ExactSamplesAndTriggerInRange(int start, int end)
    {
        var wave = new LogicCapture(2_500_000, 188, [
            new(0, "时钟", false, [1, 2, 4, 6, 7, 8, 9, 17, 63, 64, 65, 128, 129, 141, 187]),
            new(3, "RX", true, [1, 17, 18, 84, 112, 147, 158]),
            new(9, "", false, []), new(15, "", true, [])], []) { TriggerSample = 17 };
        string file = FileAt("波形.dsl");
        long edges = LogicDsl.Save(file, wave, new(start, end));
        var copy = LogicCapture.Open(file);
        Assert.Equal(end - start, copy.Count);
        Assert.Equal(wave.Rate, copy.Rate);
        Assert.Equal(start <= 17 && end > 17 ? 17L - start : null, copy.TriggerSample);
        Assert.Equal("时钟", copy.Channel(0).Name);
        Assert.Equal("RX", copy.Channel(3).Name);
        Assert.Equal(wave.Channels.Select(c => c.Id), copy.Channels.Select(c => c.Id));
        Assert.Equal(edges, copy.Channels.Sum(c => c.Edges.Length));

        using var zip = ZipFile.OpenRead(file);
        using var header = new StreamReader(zip.GetEntry("header")!.Open());
        var text = header.ReadToEnd();
        Assert.Contains("version = 3\n", text);
        Assert.Contains("capturefile = data\n", text);
        Assert.Contains("samplerate = 2500000 Hz\n", text);
        Assert.Equal(5, zip.Entries.Count);
        foreach (var channel in wave.Channels)
        {
            var stored = zip.GetEntry($"L-{channel.Id}/0")!;
            var bytes = new byte[((end - start + 63) / 64) * 8];
            Assert.Equal(bytes.Length, stored.Length);
            using var stream = stored.Open();
            stream.ReadExactly(bytes);
            for (int i = 0; i < bytes.Length * 8; i++)
            {
                bool expected = start + i < end && channel.High(start + i);
                Assert.Equal(expected, (bytes[i / 8] & (1 << (i % 8))) != 0);
                if (start + i < end) Assert.Equal(expected, copy.Channel(channel.Id).High(i));
            }
        }
    }

    [Fact]
    public void ExportWritesAliasesByPhysicalIdAndKeepsUneditedNamesAndSamples()
    {
        var source = new LogicCapture(1_000_000, 256, [
            new(0, "原始时钟", true, []), new(3, "旧名", false, [8, 12]),
            new(8, "", false, []), new(13, "", true, [27])], []) { TriggerSample = 27 };
        var aliases = new Dictionary<int, string>
        {
            [13] = @"上电\reset", [3] = "模块 TX = A", [0] = "", [7] = "未采集"
        };
        string path = FileAt("channels.dsl");
        LogicDsl.Save(path, source, new(5, 155), aliases: aliases);

        using var archive = ZipFile.OpenRead(path);
        using var reader = new StreamReader(archive.GetEntry("header")!.Open());
        var probes = reader.ReadToEnd().Split('\n').Where(line => line.StartsWith("probe")).ToArray();
        Assert.Equal(["probe0 = 原始时钟", "probe3 = 模块 TX = A", "probe8 = 8", @"probe13 = 上电\\reset"], probes);
        var copy = LogicCapture.Open(path);
        Assert.Equal("原始时钟", copy.Channel(0).Name);
        Assert.Equal("模块 TX = A", copy.Channel(3).Name);
        Assert.Equal("CH8", copy.Channel(8).Label);
        Assert.Equal(@"上电\reset", copy.Channel(13).Name);
        Assert.Equal(22, copy.TriggerSample);
        Assert.Equal([3L, 7L], copy.Channel(3).Edges);
        Assert.Equal("旧名", source.Channel(3).Name);

        string next = FileAt("copy.dsl");
        LogicDsl.Save(next, copy, new(0, copy.Count));
        Assert.Equal(copy.Channels.Select(c => c.Name), LogicCapture.Open(next).Channels.Select(c => c.Name));
    }

    [Fact]
    public void OlderSnapshotAndLongSeriesUseTheSameBlockLayout()
    {
        const int block = 1 << 24, depth = 1 << 25, count = depth + 123;
        var wave = new LogicCapture(2_000_000, count, [
            new(5, "", false, [3, block + 3, depth - 1, depth + 1, depth + 3, count - 1]),
            new(11, "", true, [])], []);
        LogicSnapshot.Save(FileAt("stop.fbwave"), wave);
        var snapshot = LogicCapture.Open(FileAt("stop.fbwave"));
        var config = new LogicSampling(wave.Rate, depth, [new(5), new(11)], Repeat: 0) { RecordingSamples = count };
        using (var index = LogicSeries.Create(FileAt("stream.fbseries"), config))
        {
            var data = new byte[depth / 8];
            Array.Fill(data, (byte)255, 0, block / 8);
            data[0] = 0xf8;
            data[block / 8] = 7;
            data[^1] = 128;
            var high = Enumerable.Repeat((byte)255, data.Length).ToArray();
            LogicSeries.Append(index, FileAt("stream-00001.dsl"), new(wave.Rate, [5, 11], [data, high], depth, 0, null), depth);
            var tail = Enumerable.Repeat((byte)255, 16).ToArray();
            tail[0] = 0xf9;
            tail[^1] = 3;
            LogicSeries.Append(index, FileAt("stream-00002.dsl"), new(wave.Rate, [5, 11], [tail, high[..16]], count - depth, depth, null), depth);
        }
        using var series = LogicSeries.Open(FileAt("stream.fbseries"));
        var aliases = new Dictionary<int, string> { [11] = "模块 RX", [5] = "SCL" };
        foreach (var view in new LogicViewport[] { new(0, count), new(3, count - 2), new(depth - 1, depth + 3) })
        {
            var saved = FileAt("stream-全程.dsl");
            long n = LogicDsl.Save(saved, series, view, overwrite: true, aliases: aliases);
            var other = FileAt("snapshot.dsl");
            Assert.Equal(n, LogicDsl.Save(other, snapshot, view, overwrite: true, aliases: aliases));
            foreach (var path in new[] { saved, other })
            {
                var copy = LogicCapture.Open(path);
                Assert.Equal("SCL", copy.Channel(5).Name);
                Assert.Equal("模块 RX", copy.Channel(11).Name);
                Assert.Equal(view.Width, copy.Count);
                Assert.Equal(wave.Rate, copy.Rate);
                Assert.Equal(wave.Channel(5).High(view.Left), copy.Channel(5).Initial);
                Assert.Equal(wave.Channel(5).Edges.Where(x => x > view.Left && x < view.Right).Select(x => x - view.Left), copy.Channel(5).Edges);
                Assert.True(copy.Channel(11).Initial);
                Assert.Empty(copy.Channel(11).Edges);
                Assert.Equal(copy.Channel(5).Edges.Length, n);
                using var zip = ZipFile.OpenRead(path);
                Assert.Equal(view.Width > depth ? 7 : 3, zip.Entries.Count);
            }
        }
        Assert.Throws<IOException>(() => LogicDsl.Save(FileAt("stream-00001.dsl"), series, new(0, count), true));
        File.Delete(FileAt("stream-00002.dsl"));
        Assert.Throws<InvalidDataException>(() => LogicDsl.Save(FileAt("snapshot.dsl"), series, new(0, count), true));
        Assert.Equal(4, LogicCapture.Open(FileAt("snapshot.dsl")).Count);
        Assert.Empty(Directory.GetFiles(_dir, "*.part"));
    }

    [Fact]
    public void SixLaneStreamSupportsLongRecordingsBeyondEightGigabytes()
    {
        Assert.Equal(1076, LogicDsl.BlockCount(18_040_051_008, 6));
        Assert.Equal(1789, LogicDsl.BlockCount(50_000_000L * 600, 6));
        Assert.Equal(8192, LogicDsl.BlockCount(1L << 37, 4));
        Assert.Throws<InvalidDataException>(() => LogicDsl.BlockCount((1L << 37) + 1, 1));
        Assert.Throws<InvalidDataException>(() => LogicDsl.BlockCount(1L << 37, 5));
        Assert.Throws<InvalidDataException>(() => LogicDsl.BlockCount(long.MaxValue, 64));
    }

    [Fact]
    public void LargeArchiveRejectsUnexpectedBlockSizesBeforeInflating()
    {
        string file = FileAt("bad.dsl");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using (var header = new StreamWriter(zip.CreateEntry("header").Open()))
                header.Write("version = 3\ndevice mode = 0\ntotal samples = 18040051008\ntotal blocks = 1076\ntotal probes = 6\nsamplerate = 50 MHz\n");
            using var data = zip.CreateEntry("L-0/0").Open();
            data.WriteByte(42);
        }
        Assert.Contains("数据块 0", Assert.Throws<InvalidDataException>(() => LogicCapture.Open(file)).Message);
    }

    private sealed class ProgressLog(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [Fact]
    public void ExportOnlyReportsCompletionOnceTheDestinationIsReadable()
    {
        var wave = new LogicCapture(50_000_000, 20_000_000, [new(4, "", true, [10, 123])], []);
        var file = FileAt("test.dsl");
        var values = new List<int>();
        var progress = new ProgressLog(value =>
        {
            values.Add(value);
            Assert.Equal(value == 100, File.Exists(file));
            if (value == 100) Assert.Equal(wave.Count, LogicCapture.Open(file).Count);
        });
        Assert.Equal(2, LogicDsl.Save(file, wave, new(0, wave.Count), progress: progress));
        Assert.Equal(0, values[0]);
        Assert.Equal(100, values[^1]);
        Assert.Contains(values, v => v is > 0 and < 100);
        Assert.Equal(values.Distinct().Order(), values);
        values.Clear();
        LogicCapture.Open(file, progress: new ProgressLog(values.Add));
        Assert.Equal(100, values[^1]);
        Assert.Contains(values, v => v is > 0 and < 100);
    }

    [Fact]
    public void FailedExportPreservesDestinationAndCleansUp()
    {
        string path = FileAt("keep.dsl");
        File.WriteAllText(path, "original");
        using var cancel = new CancellationTokenSource();
        var wave = new LogicCapture(1_000_000, 200_000_000_000, [new(7, "", true, [])], []);
        Assert.Throws<InvalidDataException>(() => LogicDsl.Save(path, wave, new(0, wave.Count), true));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogicDsl.Save(path, wave, new(10, 10), true));
        Assert.Throws<IOException>(() => LogicDsl.Save(path, wave, new(0, 50)));
        var progress = new ProgressLog(value =>
        {
            Assert.NotEqual(100, value);
            if (value > 0) cancel.Cancel();
        });
        Assert.Throws<OperationCanceledException>(() => LogicDsl.Save(path, wave, new(0, 20_000_000),
            true, progress, cancel.Token));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.part"));
    }
}
