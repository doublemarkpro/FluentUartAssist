using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

// Retention is opt-in for each confirmed folder. A folder change cannot silently extend its scope.
public sealed record CaptureRetention(int Days = 30, string LogicFolder = "", string PowerFolder = "")
{
    [JsonIgnore] public bool Enabled => Valid && (LogicFolder.Length > 0 || PowerFolder.Length > 0);
    [JsonIgnore] public bool Valid => Days is >= 1 and <= 3650 && Folder(LogicFolder) && Folder(PowerFolder);
    private static bool Folder(string path) => path != null && (path.Length == 0 || Path.IsPathFullyQualified(path));

    public bool Includes(CaptureEntry entry, DateTime utcNow) =>
        Enabled && !entry.Interrupted && entry.LastWriteUtc <= utcNow.AddDays(-Days) &&
        string.Equals(entry.Folder, entry.IsPower ? PowerFolder : LogicFolder, StringComparison.OrdinalIgnoreCase);
}

public enum CaptureFilter { All, Logic, Power, Interrupted }
public enum CaptureSort { Latest, Oldest, Largest, Smallest }

public sealed class CaptureEntry
{
    private static readonly Regex PowerName = new(
        @"^Power-(\d{8}-\d{6}-\d{3})-CH[1-4]-[a-f0-9]{32}\.dlog$", RegexOptions.CultureInvariant);
    private readonly LogicRecording? _logic;
    public bool IsPower => _logic == null;
    public bool Interrupted { get; }
    public string Folder { get; }
    public string PathName { get; }
    public string? Wave => IsPower ? PathName : _logic?.Wave;
    public DateTime Started { get; }
    public DateTime LastWriteUtc { get; }
    public long Bytes { get; }
    public string DateLabel => Started.ToString("yyyy-MM-dd HH:mm:ss");
    public string SizeLabel => RecordingPlan.Size(Bytes);
    public string Kind => IsPower ? "电源 · DLOG" : $"逻辑 · {_logic!.Parts:N0} 段";
    public string Status => Interrupted ? "异常中断" : _logic?.Stopped == true ? "手动停止" : IsPower ? "已记录" : "已完成";
    public override string ToString() => $"{DateLabel} · {Kind} · {Status} · {SizeLabel}";
    public bool Contains(string? path) => _logic?.Contains(path) ??
        (!string.IsNullOrEmpty(path) && PathName.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

    private CaptureEntry(string folder, LogicRecording logic)
    {
        _logic = logic;
        Folder = folder;
        PathName = logic.Journal;
        Interrupted = logic.Interrupted;
        Started = logic.Started;
        Bytes = logic.Bytes;
        LastWriteUtc = logic.LastWriteUtc;
    }

    private CaptureEntry(string folder, FileInfo file, DateTime started, bool interrupted)
    {
        Folder = folder;
        PathName = file.FullName;
        Interrupted = interrupted;
        Started = started;
        Bytes = file.Length;
        LastWriteUtc = file.LastWriteTimeUtc;
    }

    public static CaptureEntry[] Scan(string logicFolder, string powerFolder, CancellationToken token = default)
    {
        var entries = new List<CaptureEntry>();
        token.ThrowIfCancellationRequested();
        if (Usable(logicFolder))
            entries.AddRange(LogicRecording.Scan(logicFolder, token).Select(l => new CaptureEntry(logicFolder, l)));
        if (Usable(powerFolder))
        {
            foreach (string path in Directory.EnumerateFiles(powerFolder, "Power-*.dlog"))
            {
                token.ThrowIfCancellationRequested();
                var match = PowerName.Match(Path.GetFileName(path));
                if (!match.Success || !DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd-HHmmss-fff",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var started)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    using var file = File.OpenRead(path);
                    if (IsElog(file)) entries.Add(new CaptureEntry(powerFolder, info, started, IncompleteElog(file)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // active or inaccessible
            }
        }
        return entries.ToArray();
    }

    // Only FluentBench's generated name plus its own ELOG header is managed, never arbitrary DLOGs.
    private static bool IsElog(Stream stream)
    {
        var signature = "<dlog source=\"FluentBench ELOG\"><frame>"u8;
        Span<byte> header = stackalloc byte[signature.Length];
        return stream.ReadAtLeast(header, header.Length, false) == header.Length && header.SequenceEqual(signature);
    }

    // Read only the header. An interrupted write may leave a partial header or sample row.
    private static bool IncompleteElog(Stream stream)
    {
        try
        {
            stream.Position = 0;
            var root = PowerLog.ReadHeader(stream);
            var channel = root.Element("channel");
            if (root.Element("frame")?.Element("sense_minmax")?.Value != "1" ||
                channel == null || root.Elements("channel").Skip(1).Any()) return true;
            int row = (channel.Element("sense_volt")?.Value, channel.Element("sense_curr")?.Value) switch
            {
                ("1", "1") => 24,
                ("1", "0") or ("0", "1") => 12,
                _ => 0
            };
            long data = stream.Length - stream.Position;
            return row == 0 || data < row || data % row != 0;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or System.Xml.XmlException)
        {
            return true;
        }
    }

    private static bool Usable(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return false;
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    public void Delete()
    {
        if (!Usable(Folder)) throw new IOException("采集目录不存在或是链接目录。");
        if (_logic != null) { _logic.Delete(); return; }
        var info = new FileInfo(PathName);
        if (!info.Exists || info.IsReadOnly || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || info.Length != Bytes || info.LastWriteTimeUtc != LastWriteUtc)
            throw new IOException("电源记录已变动，请刷新后重试。");
        using (var file = File.Open(PathName, FileMode.Open, FileAccess.Read, FileShare.None))
            if (!IsElog(file)) throw new IOException("电源记录格式已变化。");
        File.Delete(PathName);
    }

    public static CaptureEntry[] Filter(IEnumerable<CaptureEntry> entries, CaptureFilter kind, DateTime? beforeUtc,
        long minBytes, CaptureSort sort)
    {
        var matches = entries.Where(e => e.Bytes >= minBytes && (beforeUtc == null || e.LastWriteUtc <= beforeUtc) &&
            kind switch
            {
                CaptureFilter.Logic => !e.IsPower,
                CaptureFilter.Power => e.IsPower,
                CaptureFilter.Interrupted => e.Interrupted,
                _ => true
            });
        return (sort switch
        {
            CaptureSort.Largest => matches.OrderByDescending(e => e.Bytes),
            CaptureSort.Smallest => matches.OrderBy(e => e.Bytes),
            CaptureSort.Oldest => matches.OrderBy(e => e.LastWriteUtc),
            _ => matches.OrderByDescending(e => e.LastWriteUtc)
        }).ToArray();
    }
}
