using System.Globalization;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

// Cleanup is scoped to generated journals, never to an extension or an entire folder.
public sealed class LogicRecording
{
    private static readonly Regex Name = new(@"^Logic-(\d{8}-\d{6}-\d{3})-[a-f0-9]{6}$", RegexOptions.CultureInvariant);
    private sealed record Member(string Path, long Bytes, DateTime Modified);
    private readonly List<Member> _files = [];
    private readonly string _journal;
    private readonly string _prefix;
    private readonly bool _ownFolder;
    public string Journal => _journal;
    public DateTime Started { get; }
    public DateTime LastWriteUtc => _files.Max(f => f.Modified);
    public bool Interrupted { get; private set; }
    public bool Stopped { get; private set; }
    public string Label { get; }
    public string? Wave { get; private set; }
    public long Bytes { get; private set; }
    public int Parts { get; private set; }
    public override string ToString() => $"{Label}    ·    {Parts:N0} 段    ·    {RecordingPlan.Size(Bytes)}";

    private LogicRecording(string journal, bool ownFolder, DateTime date)
    {
        _journal = journal;
        _prefix = journal[..^4];
        _ownFolder = ownFolder;
        Started = date;
        Label = $"{date:yyyy-MM-dd HH:mm:ss.fff}   {(ownFolder ? "长时记录" : "采集")}";
    }

    public bool Contains(string? path) => !string.IsNullOrEmpty(path) &&
        Path.GetFullPath(path).StartsWith(_prefix, StringComparison.OrdinalIgnoreCase);

    private static bool Link(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    // Only a complete, matching manifest is eligible for unattended removal.
    // The general storage browser also accepts partial journals for recovery.
    public static LogicRecording StreamCache(LogicSeries series, CancellationToken token = default)
    {
        string file = series.Path;
        string dir = Path.GetDirectoryName(file)!;
        string name = Path.GetFileNameWithoutExtension(file);
        var match = Name.Match(name);
        if (!match.Success || Path.GetFileName(dir) != name || Link(dir) ||
            !DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd-HHmmss-fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new IOException("不是本次采集生成的分段目录。");
        var recording = new LogicRecording(Path.ChangeExtension(file, ".txt"), true, date);
        if (!recording.ReadJournal(token, series) || recording.Wave != file || recording.Parts != series.Segments ||
            recording._files.Count != series.Segments + 2 || recording.Bytes != series.StorageBytes)
            throw new IOException("采集日志与分段不一致。");
        return recording;
    }

    public static LogicRecording[] Scan(string folder, CancellationToken token = default)
    {
        if (!Directory.Exists(folder)) return [];
        var records = new List<LogicRecording>();
        void Visit(string journal, bool ownFolder)
        {
            token.ThrowIfCancellationRequested();
            var match = Name.Match(Path.GetFileNameWithoutExtension(journal));
            if (!match.Success || !DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd-HHmmss-fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return;
            try
            {
                var item = new LogicRecording(journal, ownFolder, date);
                if (item.ReadJournal(token)) records.Add(item);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // busy / removed
        }
        foreach (var file in Directory.EnumerateFiles(folder, "Logic-*.txt")) Visit(file, false);
        foreach (var dir in Directory.EnumerateDirectories(folder, "Logic-*"))
        {
            var name = Path.GetFileName(dir);
            token.ThrowIfCancellationRequested();
            if (!Name.IsMatch(name)) continue;
            try { if (!Link(dir)) Visit(Path.Combine(dir, name + ".txt"), true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return records.OrderByDescending(r => r.Label).ToArray();
    }

    private bool ReadJournal(CancellationToken token, LogicSeries? series = null)
    {
        bool Add(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            _files.Add(new(path, info.Length, info.LastWriteTimeUtc));
            Bytes += info.Length;
            return true;
        }
        if (!Add(_journal) || _files[0].Bytes > 128L << 20) return false;
        using var reader = File.OpenText(_journal);
        if (reader.ReadLine()?.StartsWith("采样率 ") != true || reader.ReadLine() != "文件\t首样点\t样点数\t段内触发点") return false;
        int next = 1;
        string? last = null;
        while (reader.ReadLine() is { } line)
        {
            last = line;
            token.ThrowIfCancellationRequested();
            string part = $"{_prefix}-{next:D5}.dsl";
            if (line.StartsWith(Path.GetFileName(part) + "\t", StringComparison.Ordinal))
            {
                next++;
                if (Add(part)) { Wave = part; Parts++; }
                else if (series != null) return false;
            }
            else if (line.StartsWith($"全程波形\t{Path.GetFileName(_prefix)}.fbwave\t", StringComparison.Ordinal))
            {
                if (Add(_prefix + ".fbwave")) Wave = _prefix + ".fbwave";
                else Interrupted = true;
            }
        }
        if (series != null && (last == null || !last.StartsWith("已完成 · ") && !last.StartsWith("手动停止 · ") ||
            !last.Contains($"已接收 {series.Count} · 已保存 {series.Segments} 段"))) return false;
        Stopped = last?.StartsWith("手动停止 · ", StringComparison.Ordinal) == true;
        Interrupted |= Parts == 0 || next - 1 != Parts || last == null ||
            (!Stopped && !last.StartsWith("已完成 · ", StringComparison.Ordinal)) ||
            !last.Contains($"已保存 {Parts} 段", StringComparison.Ordinal);
        if (_ownFolder && Add(_prefix + LogicSeries.Extension))
        {
            using var index = File.OpenRead(_prefix + LogicSeries.Extension);
            if (Parts > 0) Wave = index.Name;
        }
        else if (_ownFolder) Interrupted = true;
        return true;
    }

    // Verify the snapshot again after confirmation. Keep the journal until all data is gone.
    public void Delete()
    {
        string dir = Path.GetDirectoryName(_journal)!;
        if (Link(dir)) throw new IOException("不能清理链接目录。");
        using (var guard = File.Open(_journal, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            foreach (var file in _files)
            {
                var info = new FileInfo(file.Path);
                if (!info.Exists || info.Length != file.Bytes || info.LastWriteTimeUtc != file.Modified || info.IsReadOnly ||
                    info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("记录已变动，请刷新后重试。");
                if (file.Path != _journal)
                {
                    using var check = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.None);
                }
            }
            // An open timeline holds a read lease on the index. Remove that entry first.
            for (int i = _files.Count - 1; i >= 1; i--) File.Delete(_files[i].Path);
        }
        File.Delete(_journal);
        if (_ownFolder && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir, false);
    }
}
