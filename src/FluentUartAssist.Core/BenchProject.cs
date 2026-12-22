using System.Text.Json;

namespace FluentUartAssist.Core;

// A project contains references and view settings only. Never serialize a capture,
// a decoded row, or a FrameSpec (including private protocol layouts).
public sealed record LogicSetup(string File, long Rate, long Count, LogicBus[] Decoders, int[] Visible,
    long Left, long Right, long A, long B, long RangeStart, long RangeEnd,
    bool Snap, WireDisplay Display, string? ProtocolFile = null, bool SessionRule = false,
    bool Mixed = false, int Tx = -1, int Rx = -1, int Timeout = 1000, double Gap = 3.5,
    bool SplitLines = true, PayloadField? ManualField = null, int[]? ChannelOrder = null,
    LogicPresentation? Presentation = null, bool Pending = false)
{
    public LogicReport Decode(LogicCapture capture, FrameSpec? session, CancellationToken token)
    {
        if (Rate != capture.Rate || Count != capture.Count || !(0 <= Left && Left < Right && Right <= Count) ||
            !(0 <= A && A < B && B <= Count) || !(0 <= RangeStart && RangeStart < RangeEnd && RangeEnd <= Count) ||
            Decoders is not { Length: <= 64 } || Visible is not { Length: > 0 and <= 64 } ||
            !Enum.IsDefined(Display) || Decoders.Any(d => d == null || !Enum.IsDefined(d.Kind) || !Enum.IsDefined(d.Format) ||
                !Enum.IsDefined(d.TextEncoding) ||
                d.A < 0 || d.Kind == LogicKind.I2c && d.B < 0 || d.Kind == LogicKind.Spi && d.B < 0 && d.C < 0))
            throw new InvalidDataException("工程的逻辑采集参数、通道或时间范围无效。");
        if (Visible.Distinct().Count() != Visible.Length || ChannelOrder != null &&
            (ChannelOrder.Length != capture.Channels.Length ||
             !ChannelOrder.Order().SequenceEqual(capture.Channels.Select(c => c.Id).Order())))
            throw new InvalidDataException("工程的通道顺序无效。");
        foreach (int pin in Visible) capture.Channel(pin);
        Presentation?.Validate(capture);
        bool Serial(int pin) => Decoders.Any(d => d.A == pin && d.Kind is LogicKind.Uart or LogicKind.Modbus);
        if ((Tx != -1 || Rx != -1) && (Tx == Rx || !Serial(Tx) || !Serial(Rx)))
            throw new InvalidDataException("工程的收发通道无效。");
        if ((SessionRule && ProtocolFile != null) || (ManualField != null && (SessionRule || ProtocolFile != null)))
            throw new InvalidDataException("工程中的协议来源冲突。");
        var spec = ProtocolFile != null ? WirePackage.Read(ProtocolFile) : SessionRule ? session : null;
        if ((SessionRule || Mixed) && spec == null) throw new InvalidDataException("缺少工程需要的解析规则。");
        ManualField?.Validate(FrameSpec.MaxSize);
        var plan = new LogicPlan(Decoders, spec, Tx, Rx, Timeout, Gap, SplitLines, Mixed);
        if (Pending || Decoders.Length == 0)
        {
            token.ThrowIfCancellationRequested();
            foreach (var pin in Decoders.SelectMany(b => b.Pins)) capture.Channel(pin);
            return new(capture, plan, [], ManualField) { Pending = true };
        }
        return new(capture, plan, LogicDecoder.Decode(capture, plan, token), ManualField);
    }
}

public sealed record PowerSetup(string File, int Count, double Interval, string Trace, string[] Hidden,
    int First, int Last, int? M1, int? M2, double Magnification, bool Peaks, int Mode, double? Voltage)
{
    public PowerTrace Validate(PowerLog log)
    {
        if (Count != log.Count || Interval != log.Interval || Hidden is not { Length: <= 256 } ||
            First < 0 || Last >= Count || Last < First || M1 < 0 || M1 >= Count || M2 < 0 || M2 >= Count ||
            Mode is not (0 or 1) || Magnification is not (>= .001 and <= 1000) ||
            Hidden.Contains(Trace) || Hidden.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("工程的电源采集参数或游标无效。");
        return log.Traces.FirstOrDefault(t => t.Key == Trace) ?? throw new InvalidDataException("电源记录中缺少所选曲线。");
    }
}

public sealed record BenchProject(LogicSetup? Logic, PowerSetup? Power, TimeReference? Reference,
    bool PowerPage, bool ExpandWaves, int Version = 1, BenchWorkspace? Workspace = null)
{
    private BenchProject Paths(string path, bool writing)
    {
        Workspace?.Validate();
        if (Version != (Workspace == null ? 1 : 2) || Workspace == null && Logic == null && Power == null ||
            Reference != null && (Logic == null || Power == null))
            throw new InvalidDataException("工程版本或文件关联无效。");
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string Source(string file, params string[] extensions)
        {
            if (string.IsNullOrWhiteSpace(file) || !extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("工程引用的文件类型无效。");
            string full = Path.GetFullPath(file, directory);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal) ||
                OperatingSystem.IsWindows() && (full.AsSpan(2).Contains(':') || new DriveInfo(full).DriveType == DriveType.Network))
                throw new InvalidDataException("工程仅支持本机文件。");
            if (!writing) return full;
            string relative = Path.GetRelativePath(directory, full);
            return relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : relative;
        }
        return this with
        {
            Workspace = Workspace?.LogFile is string log ? Workspace with { LogFile = Source(log, ".fblog") } : Workspace,
            Logic = Logic == null ? null : Logic with
            {
                File = Source(Logic.File, ".dsl", LogicSnapshot.Extension),
                ProtocolFile = Logic.ProtocolFile == null ? null : Source(Logic.ProtocolFile, ".fuaprotocol", ".json")
            },
            Power = Power == null ? null : Power with { File = Source(Power.File, ".dlog") }
        };
    }

    public void Save(string path)
    {
        if (!path.EndsWith(".fbproj", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("请选择 .fbproj 文件。");
        LocalFiles.Save(path, Paths(path, true));
    }

    public static BenchProject Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new InvalidDataException("工程文件过大。");
        var project = JsonSerializer.Deserialize<BenchProject>(file) ?? throw new InvalidDataException("工程文件为空。");
        return project.Paths(path, false);
    }
}
