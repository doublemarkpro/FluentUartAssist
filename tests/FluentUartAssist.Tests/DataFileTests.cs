using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class DataFileTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("record-");
    private readonly DataFileEngine _engine = new(RecordLayout.Demo);
    private static FileJob Example => new("generate", "layout", Count: 81, Seed: 52, Start: "2026-01-02 10:30:00.500", Interval: "0.125");
    private string FileOf(string name) => Path.Combine(_work.FullName, name);
    public void Dispose() => _work.Delete(true);

    [Fact]
    public async Task PreviewAndFullOutputUseSameSeedAndClock()
    {
        var engine = new DataFileEngine(RecordLayout.Parse(RecordLayout.Demo.ToJson()));
        var (_, preview) = await engine.WriteAsync(Example with { Preview = true }, _work.FullName, default);
        Assert.Empty(_work.GetFileSystemInfos());
        var (file, _) = await engine.WriteAsync(Example, _work.FullName, default);
        var actual = await engine.ReadAsync("layout", file, 0, default);
        Assert.Equal(5, preview.Rows.Length);
        for (int i = 0; i < 5; i++) Assert.Equal(preview.Rows[i], actual.Rows[i]);
        Assert.Equal(125, long.Parse(actual.Rows[1][1]) - long.Parse(actual.Rows[0][1]));
        Assert.Equal("A0 01", actual.Rows[0][4]);
        Assert.Equal(4 + 81 * 20, new FileInfo(file).Length);
        Assert.Equal("01000000", Convert.ToHexString(File.ReadAllBytes(file), 4, 4));
        var last = await engine.ReadAsync("layout", file, 80, default);
        Assert.Equal("81", Assert.Single(last.Rows)[0]);
        await Assert.ThrowsAsync<ArgumentException>(() => engine.ReadAsync("layout", file, 81, default));
    }

    [Fact]
    public async Task ArbitraryByteOrderAndSignedValuesRoundTrip()
    {
        var engine = new DataFileEngine(new("test", "demo.raw", 12, "",
        [
            new("signed", ValueTypeCode.Int16, 0, "BA", Value: "-3"),
            new("word", ValueTypeCode.UInt32, 2, "CADB", Value: "16909060"),
            new("float", ValueTypeCode.Float32, 6, "BADC", Value: "1"),
            new("text", ValueTypeCode.ASCII, 10, Length: 2, Value: "OK")
        ]));
        var (file, _) = await engine.WriteAsync(Example with { Count = 1 }, _work.FullName, default);
        Assert.Equal("FDFF02040103803F00004F4B", Convert.ToHexString(File.ReadAllBytes(file)));
        var row = Assert.Single((await engine.ReadAsync("layout", file, 0, default)).Rows);
        Assert.Equal(new[] { "-3", "16909060", "1", "OK" }, row);
    }

    [Fact]
    public async Task PreserveCompleteRecordsAndReportPartialTail()
    {
        var (path, _) = await _engine.WriteAsync(Example, _work.FullName, default);
        using (var stream = File.OpenWrite(path)) stream.SetLength(stream.Length - 1);
        var last = await _engine.ReadAsync("layout", path, 79, default);
        Assert.Equal(80, last.Total);
        Assert.Equal(19, last.Trailing);
        using (var stream = File.OpenWrite(path)) stream.WriteByte(0);
        await Assert.ThrowsAsync<InvalidDataException>(() => _engine.ReadAsync("layout", path, 0, default));
    }

    [Fact]
    public async Task ExportAllRowsAndRefuseToOverwrite()
    {
        var (file, _) = await _engine.WriteAsync(Example, _work.FullName, default);
        var job = new FileJob("export", "layout", Input: file, Kind: "csv");
        var (output, _) = await _engine.WriteAsync(job, _work.FullName, default);
        Assert.Equal(82, File.ReadAllLines(output).Length);
        await Assert.ThrowsAsync<IOException>(() => _engine.WriteAsync(job, _work.FullName, default));
        await Assert.ThrowsAsync<IOException>(() => _engine.WriteAsync(job, _work.FullName, default, overwrite: true));
        await Assert.ThrowsAsync<ArgumentException>(() => _engine.WriteAsync(job with { Kind = "txt" }, _work.FullName, default));
        Assert.Empty(_work.GetFiles("*.txt"));
        await Assert.ThrowsAsync<IOException>(() => _engine.WriteAsync(Example, _work.FullName, default));
    }

    [Fact]
    public async Task ConfirmedGenerationReplacesOnlyCompletedFiles()
    {
        var (path, _) = await _engine.WriteAsync(Example, _work.FullName, default);
        byte[] original = File.ReadAllBytes(path);
        var failing = new DataFileEngine(new("range", Path.GetFileName(path), 1, "",
            [new("n", ValueTypeCode.UInt8, 0, Rule: GenerationRule.Step, Value: "254", Step: 1)]));
        await Assert.ThrowsAsync<OverflowException>(() => failing.WriteAsync(Example, _work.FullName, default, overwrite: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.WriteAsync(Example, _work.FullName, new(true), overwrite: true));
        Assert.Equal(original, File.ReadAllBytes(path));
        await _engine.WriteAsync(Example with { Count = 1 }, _work.FullName, default, overwrite: true);
        Assert.Equal(1, (await _engine.ReadAsync("layout", path, 0, default)).Total);
        Assert.Single(_work.GetFileSystemInfos());
    }

    [Fact]
    public async Task NoPartialOutputAfterFailureOrCancellation()
    {
        var engine = new DataFileEngine(new("range", "demo.dat", 1, "",
            [new("n", ValueTypeCode.UInt8, 0, Rule: GenerationRule.Step, Value: "254", Step: 1)]));
        await Assert.ThrowsAsync<OverflowException>(() => engine.WriteAsync(Example, _work.FullName, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.WriteAsync(Example, _work.FullName, new(true)));
        Assert.Empty(_work.GetFileSystemInfos());
    }

    [Fact]
    public void RejectExecutableFieldsAndUnsafePaths()
    {
        var template = RecordLayout.Demo;
        Assert.Throws<JsonException>(() => RecordLayout.Parse(template.ToJson().Insert(1, "\"Executable\":\"anything.exe\",")));
        foreach (string path in new[] { "../file.dat", "hello.exe", "readme.txt:stream.dat", @"C:\logs.dat" })
            Assert.Throws<InvalidDataException>(() => (template with { FileName = path }).Validate());
        Assert.Throws<InvalidDataException>(() => (template with { Fields = [template.Fields[0], template.Fields[0] with { Name = "duplicate" }] }).Validate());
        Assert.Throws<ArgumentException>(() => (template with { RecordBytes = 10 }).Validate());
    }

    [Fact]
    public void CheckExtensionRepliesBeforeRendering()
    {
        var request = new FileJob("read");
        var good = new FileReply { Columns = ["val"], Total = 1, RecordBytes = 4, Rows = [["123"]] };
        good.Check(request);
        Assert.Throws<InvalidDataException>(() => (good with { Rows = [["a", "b"]] }).Check(request));
        Assert.Throws<InvalidDataException>(() => (good with { Total = -1 }).Check(request));
        Assert.Throws<InvalidDataException>(() => (good with { Trailing = 4 }).Check(request));
        Assert.Throws<InvalidDataException>(() => (good with { Error = "failed" }).Check(request));
        Assert.Throws<InvalidDataException>(() => new FileReply().Check(new("catalog")));
    }

    [Fact]
    public async Task CsvMatchesDisplayForByteOrdersExactIntegersAndInvalidFloats()
    {
        var engine = new DataFileEngine(new("test", "demo.dat", 44, "",
        [
            new("a", ValueTypeCode.Int8, 0, Value: "-8"),
            new("b", ValueTypeCode.Int16, 1, "BA", Value: "-200"),
            new("c", ValueTypeCode.Int32, 3, "CADB", Value: "-9999"),
            new("d", ValueTypeCode.Int64, 7, "HGFEDCBA", Value: "-9223372036854775808"),
            new("e", ValueTypeCode.UInt64, 15, "BADCFEHG", Value: "18446744073709551615"),
            new("f", ValueTypeCode.Float32, 23, "CDAB", Value: "-1.23456"),
            new("g", ValueTypeCode.Float64, 27, "HGFEDCBA", Value: "1234.50"),
            new("h", ValueTypeCode.HEX, 35, "BA", Length: 2, Value: "AA 0F"),
            new("i", ValueTypeCode.Float32, 37),
            new("j", ValueTypeCode.UTF8, 41, Length: 3, Value: "文")
        ]));
        var (file, _) = await engine.WriteAsync(Example with { Count = 1 }, _work.FullName, default);
        using (var raw = File.OpenWrite(file))
        {
            raw.Position = 37;
            raw.Write([0x7F, 0x80, 0, 0]);
        }
        var row = Assert.Single((await engine.ReadAsync("layout", file, 0, default)).Rows);
        var (output, _) = await engine.WriteAsync(new("export", "layout", Input: file, Kind: "csv"), _work.FullName, default);
        Assert.Equal("\"" + string.Join("\",\"", row) + "\"", File.ReadAllLines(output)[1]);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(output)[..3]);
    }

    [Fact]
    public async Task CsvEscapesQuotesAndProtectsTextCells()
    {
        var engine = new DataFileEngine(new("sample", "test.bin", 16, "",
        [
            new("x,y", ValueTypeCode.ASCII, 0, Length: 8, Value: "a,\"b\""),
            new("f", ValueTypeCode.ASCII, 8, Length: 8, Value: "=1+1")
        ]));
        var (file, _) = await engine.WriteAsync(Example with { Count = 1 }, _work.FullName, default);
        var (output, _) = await engine.WriteAsync(new("export", "layout", Input: file, Kind: "csv"), _work.FullName, default);
        Assert.Equal(new[] { "\"x,y\",\"f\"", "\"a,\"\"b\"\"\",\"'=1+1\"" }, File.ReadAllLines(output));
    }

    [Fact]
    public void LegacyRegistrationDefaultsToAutomaticAndOptOutPersists()
    {
        string file = FileOf("fixture.exe"), path = FileOf("engine.json");
        File.WriteAllText(file, "test");
        var expected = FileProvider.Identify(file);
        LocalFiles.Save(path, new { expected.Executable, expected.Sha256 });
        Assert.Equal(expected, FileProvider.ReadRegistration(path));
        Assert.True(FileProvider.ReadRegistration(path).AutoConnect);
        LocalFiles.Save(path, expected with { AutoConnect = false });
        Assert.False(FileProvider.ReadRegistration(path).AutoConnect);
    }

    [Fact]
    public void RegistrationRejectsRelativePathsAndMissingFingerprints()
    {
        var path = FileOf("engine.json");
        LocalFiles.Save(path, new { Executable = "relative.exe", Sha256 = new string('0', 64) });
        Assert.Throws<InvalidDataException>(() => FileProvider.ReadRegistration(path));
        LocalFiles.Save(path, new { Executable = FileOf("fixture.exe") });
        Assert.Throws<InvalidDataException>(() => FileProvider.ReadRegistration(path));
    }

    [Fact]
    public async Task ChangedExtensionIsRejectedBeforeLaunch()
    {
        string path = FileOf("fixture.exe");
        File.WriteAllText(path, "test");
        var provider = FileProvider.Identify(path);
        File.AppendAllText(path, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.InvokeAsync(new("catalog"), default));
    }
}
