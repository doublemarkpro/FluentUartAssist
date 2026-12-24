using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace FluentUartAssist.Core;

public enum ElogQuantity { Both, Current, Voltage }
public enum ElogRange { Auto, Maximum, Micro10, Milli1, Milli100 }

public sealed record ElogSettings(N6705Module Module, ElogQuantity Quantity, ElogRange Range,
    double Period, int Seconds, string Directory)
{
    public const int DefaultDelayMs = 200;
    public const int MaxDelayMs = 86_400_000;
    public int OutputDelayMs { get; init; } = DefaultDelayMs;
    public bool Voltage => Quantity != ElogQuantity.Current;
    public bool Current => Quantity != ElogQuantity.Voltage;
    // Each measured quantity stores three big-endian floats. Power is derived.
    public int BytesPerSample => Quantity == ElogQuantity.Both ? 24 : 12;
    public int Capacity => 256 * 1024 * 1024 / BytesPerSample;
    public int SampleLimit(double period) => Seconds > 0 ? Math.Min(Capacity, (int)Math.Ceiling(Seconds / period)) : Capacity;

    // Reserve room for post-start samples within both the timed and single-file limits.
    public int DelayLimitMs(double period) =>
        (int)Math.Min(MaxDelayMs, Math.Floor((SampleLimit(period) - 1) * period * 1000));

    internal void ValidateDelay(double period)
    {
        int max = DelayLimitMs(period);
        if (OutputDelayMs < 1 || OutputDelayMs > max)
            throw new ArgumentException($"上电延时应为 1 至 {max} ms，请缩短延时或延长记录时长。");
    }

    internal void Validate()
    {
        if (!Enum.IsDefined(Quantity) || !Enum.IsDefined(Range) || Period is not (>= 0.001024 and <= 0.1024)
            || Seconds is < 0 or > 86400 || string.IsNullOrWhiteSpace(Directory))
            throw new ArgumentException("请检查采样间隔、时长和保存路径。");
        if (Quantity == ElogQuantity.Both && !Module.Simultaneous)
            throw new ArgumentException("该模块请单独记录电流或电压。");
        if (Current && Range switch
            {
                ElogRange.Auto => !Module.AutoRange, ElogRange.Micro10 => !Module.TenMicroamps,
                ElogRange.Maximum => false, _ => !Module.Smu
            }) throw new ArgumentException("该模块不支持所选电流量程。");
    }
}

public readonly record struct ElogSample(float Voltage, float Current, float MinimumVoltage, float PeakCurrent,
    float MaximumVoltage = float.NaN, float MinimumCurrent = float.NaN)
{
    public float Power => Voltage * Current;
    public float Value(int lane) => lane switch { 0 => Voltage, 1 => Current, 2 => Power, _ => throw new ArgumentOutOfRangeException(nameof(lane)) };
}

public sealed record ElogWindow(ElogSettings Settings, double Period, double? Amperes, int Count,
    int Invalid, ElogSample[] Points)
{
    public double Time(int index) => (Count - Points.Length + index) * Period;
    public bool Limited => Count >= Settings.Capacity;
    public string? FilePath { get; internal init; }
    public long FileBytes { get; internal init; }
    public long ExpectedBytes => Count == 0 ? N6705Record.EstimateBytes(Settings) :
        FileBytes + (Settings.SampleLimit(Period) - Count) * Settings.BytesPerSample;

    public async Task ExportDlogAsync(string destination, CancellationToken token = default)
    {
        if (FilePath == null || Count == 0 || FileBytes <= 0) throw new InvalidOperationException("还没有可导出的采样点。");
        if (string.Equals(Path.GetFullPath(destination), Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("请另选文件名，不能覆盖自动保存的原始记录。");
        // The writer can continue appending. Only copy the fully flushed rows in this snapshot.
        await using var source = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await PowerFileExport.SaveAsync(source, FileBytes, destination, token).ConfigureAwait(false);
    }
}

// Preserve both min/max pairs for live measurements as well as the DLOG file.
public sealed class N6705Record(ElogSettings settings)
{
    private readonly Lock _gate = new();
    public ElogHistory History { get; } = new(settings);
    private int _count, _invalid;
    private long _fileBytes;
    private double _period;
    private double? _amperes;
    public ElogSettings Settings => settings;
    public string? Path { get; private set; }

    public static long EstimateBytes(ElogSettings s) =>
        Header(s, DateTime.Now, s.Period, null).Length + 8L + (long)s.SampleLimit(s.Period) * s.BytesPerSample;

    public ElogWindow Window(double seconds)
    {
        lock (_gate)
        {
            int n = _count == 0 ? 0 : (int)Math.Clamp(Math.Ceiling(seconds / _period), 0, Math.Min(12000, _count));
            var data = new ElogSample[n];
            for (int i = 0; i < n; i++) data[i] = History[_count - n + i];
            return new(settings, _period, _amperes, _count, _invalid, data) { FilePath = Path, FileBytes = _fileBytes };
        }
    }

    internal void Record(double period, double? amperes, Func<byte[]> fetch, CancellationToken token, Action? afterBaseline = null)
    {
        lock (_gate) { _period = period; _amperes = amperes; }
        int row = settings.BytesPerSample;
        int limit = settings.SampleLimit(period);
        FileStream? file = null;
        var started = DateTime.Now;
        var last = Stopwatch.StartNew();
        try
        {
            while (_count < limit && !token.IsCancellationRequested)
            {
                if (token.WaitHandle.WaitOne(80)) break;
                var block = fetch();
                if (last.Elapsed.TotalSeconds >= 18)
                    throw new IOException("数据读取中断过久，已停止记录以免丢点。");
                if (block.Length == 0)
                {
                    if (last.Elapsed.TotalSeconds > 3)
                        throw new IOException("ELOG 未返回数据。请检查仪器是否切换到示波器或内部记录模式。");
                    continue;
                }
                if (block.Length % row != 0 || block.Length > row * 1000)
                    throw new InvalidDataException("ELOG 返回的列数或长度与测量配置不一致。");
                last.Restart();
                int n = Math.Min(limit - _count, block.Length / row);
                if (file == null)
                {
                    string name = $"Power-{started:yyyyMMdd-HHmmss-fff}-CH{settings.Module.Channel}-{Guid.NewGuid():N}.dlog";
                    string path = System.IO.Path.Combine(settings.Directory, name);
                    file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
                    file.Write(Header(settings, started, period, amperes));
                    file.Write(new byte[8]);
                    Path = path;
                }
                // FETC:ELOG? returns Iavg,Imin,Imax,Vavg,Vmin,Vmax. DLOG puts voltage first.
                if (row == 24)
                    for (int offset = 0; offset < row * n; offset += row)
                        for (int j = offset; j < offset + 12; j++)
                            (block[j], block[j + 12]) = (block[j + 12], block[j]);
                file.Write(block, 0, n * row);
                file.Flush();
                lock (_gate)
                {
                    _fileBytes = file.Position;
                    for (int i = 0; i < n * row; i += row)
                    {
                        int a = i + row - 12;
                        float v = settings.Voltage ? Read(block, i) : float.NaN;
                        float c = settings.Current ? Read(block, a) : float.NaN;
                        float min = settings.Voltage ? Read(block, i + 4) : float.NaN;
                        float peak = settings.Current ? Read(block, a + 8) : float.NaN;
                        float max = settings.Voltage ? Read(block, i + 8) : float.NaN;
                        float low = settings.Current ? Read(block, a + 4) : float.NaN;
                        if (settings.Voltage && !(float.IsFinite(v) && float.IsFinite(min) && float.IsFinite(max)) ||
                            settings.Current && !(float.IsFinite(c) && float.IsFinite(peak) && float.IsFinite(low)))
                            _invalid++;
                        History.Append(new(v, c, min, peak, max, low));
                        _count++;
                    }
                }
                if (afterBaseline != null && !token.IsCancellationRequested)
                {
                    if (_invalid != 0) throw new InvalidOperationException("基线含超量程或无效读数，已取消上电。");
                    if (_count >= limit) throw new InvalidOperationException("记录已结束，未开启输出。请延长记录时长或缩短延时。");
                    // Keep draining ELOG while waiting. Only credit complete samples already written to disk.
                    if (_count * period < settings.OutputDelayMs / 1000d) continue;
                    afterBaseline();
                    afterBaseline = null;
                }
            }
        }
        finally { file?.Dispose(); }
    }

    private static float Read(byte[] data, int position)
    {
        float f = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(position));
        return float.IsFinite(f) && Math.Abs(f) <= 1e6 ? f : float.NaN;
    }

    private static byte[] Header(ElogSettings settings, DateTime started, double period, double? amperes)
    {
        var xml = new XElement("dlog", new XAttribute("source", "FluentBench ELOG"),
            new XElement("frame", new XElement("tint", period), new XElement("time", settings.Seconds),
                new XElement("sense_minmax", 1),
                new XElement("date", started.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture))),
            new XElement("channel", new XAttribute("id", settings.Module.Channel),
                new XElement("ident", new XElement("model", settings.Module.Model)),
                new XElement("sense_volt", settings.Voltage ? 1 : 0), new XElement("sense_curr", settings.Current ? 1 : 0),
                settings.Current ? new XElement("current_range", amperes?.ToString("R", CultureInfo.InvariantCulture) ?? "AUTO") : null));
        return Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting) + "\n");
    }
}

public sealed partial class N6705
{
    private bool _logging;

    public void Capture(N6705Record record, CancellationToken token) => Capture(record, token, null, null);

    public void CaptureWithOutput(N6705Record record, N6705Output confirmed, Action<N6705Output> onEnabled,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(onEnabled);
        if (confirmed is not { Enabled: false, Voltage: >= 0, Limit: > 0 } || !record.Settings.Module.CanSource)
            throw new InvalidOperationException("请先关闭输出并核对设定电压与限流。");
        Capture(record, token, confirmed, onEnabled);
    }

    private void Capture(N6705Record record, CancellationToken token, N6705Output? confirmed, Action<N6705Output>? onEnabled)
    {
        var s = record.Settings;
        s.Validate();
        if (confirmed != null) s.ValidateDelay(s.Period);
        if (!LoggerAvailable) throw new InvalidOperationException("本机选件 055 未提供 ELOG。");
        Directory.CreateDirectory(s.Directory);
        lock (_gate)
        {
            if (_logging || record.Path != null) throw new InvalidOperationException("请新建记录并确认上一次采集已停止。");
            _logging = true;
        }
        string? format = null, order = null;
        bool running = false;
        try
        {
            var (period, amperes) = Access(s.Module, ch =>
            {
                token.ThrowIfCancellationRequested();
                Check("启动前检查");
                if (confirmed != null && ReadOutput(s.Module, ch) != confirmed)
                    throw new InvalidOperationException("输出状态或设定已变化，已取消采集与上电。");
                format = Ask("FORM?").StartsWith("ASC", StringComparison.OrdinalIgnoreCase) ? "ASC" : "REAL";
                order = Ask("FORM:BORD?").StartsWith("SWAP", StringComparison.OrdinalIgnoreCase) ? "SWAP" : "NORM";
                _io.Write("FORM REAL");
                _io.Write("FORM:BORD NORM");
                Check("设置二进制传输");
                var result = Configure(s, ch);
                if (confirmed != null) s.ValidateDelay(result.Period);
                token.ThrowIfCancellationRequested();
                _io.Write($"TRIG:ELOG:SOUR IMM,{ch}");
                Check("配置立即触发");
                _io.Write($"INIT:ELOG {ch}");
                Check("启动 ELOG");
                running = true;
                return result;
            });
            record.Record(period, amperes, () => Access(s.Module, ch =>
            {
                var block = _io.Block($"FETC:ELOG? 1000,{ch}");
                Check("读取 ELOG");
                return block;
            }), token, confirmed == null ? null : () =>
            {
                token.ThrowIfCancellationRequested();
                var output = Switch(s.Module, true, confirmed, token);
                onEnabled!(output);
            });
        }
        finally
        {
            lock (_gate)
            {
                _logging = false;
                if (!_disposed && format != null)
                    Access(s.Module, ch =>
                    {
                        if (running) _io.Write($"ABOR:ELOG {ch}");
                        if (order == "SWAP") _io.Write("FORM:BORD SWAP");
                        if (format == "ASC") _io.Write("FORM ASC");
                        Check("结束 ELOG");
                        return true;
                    });
            }
        }
    }

    private (double Period, double? Amperes) Configure(ElogSettings s, string ch)
    {
        void Set(string key, string value) => _io.Write($"SENS:ELOG:{key} {value},{ch}");
        void Function(string key, bool value)
        {
            Set($"FUNC:{key}", value ? "ON" : "OFF");
            if (value) Set($"FUNC:{key}:MINM", "ON");
        }
        // Disable the unwanted input first on single-converter modules.
        if (!s.Voltage) Function("VOLT", false);
        if (!s.Current) Function("CURR", false);
        if (s.Voltage) Function("VOLT", true);
        if (s.Current) Function("CURR", true);
        Check("设置记录量");
        foreach (string key in new[] { "CURR", "VOLT" })
        {
            bool enabled = key == "VOLT" ? s.Voltage : s.Current;
            if (Flag($"SENS:ELOG:FUNC:{key}? {ch}") != enabled ||
                enabled && !Flag($"SENS:ELOG:FUNC:{key}:MINM? {ch}"))
                throw new InvalidOperationException("仪器未接受记录配置，请尝试仅电流或仅电压。");
        }
        double? amperes = null;
        if (s.Voltage)
        {
            if (s.Module.AutoRange) Set("VOLT:RANG:AUTO", "ON");
            else Set("VOLT:RANG", "MAX");
        }
        if (s.Current)
        {
            bool auto = s.Range == ElogRange.Auto;
            if (s.Module.AutoRange)
            {
                Set("CURR:RANG:AUTO", auto ? "ON" : "OFF");
                Check("设置自动量程");
                if (Flag($"SENS:ELOG:CURR:RANG:AUTO? {ch}") != auto)
                    throw new InvalidOperationException("电流 Auto 量程回读不符，已取消采集。");
            }
            if (!auto)
            {
                double requested = s.Range switch
                {
                    ElogRange.Micro10 => 1e-5, ElogRange.Milli1 => .001, ElogRange.Milli100 => .1, _ => 0
                };
                Set("CURR:RANG", requested == 0 ? "MAX" : Scalar(requested));
                Check("设置电流量程");
                amperes = Number($"SENS:ELOG:CURR:RANG? {ch}");
                // The query returns the upper measurable value, including any small overrange margin.
                if (amperes <= 0 || requested != 0 && (amperes < requested * .99 || amperes >= requested * 2))
                    throw new InvalidOperationException($"电流量程回读为 {amperes:G6} A，与所选档位不符。");
            }
        }
        Check("检查记录量程");
        Set("PER", Scalar(s.Period));
        Check("设置采样间隔");
        double actual = Number($"SENS:ELOG:PER? {ch}");
        if (actual is < 0.001 or > 1) throw new InvalidDataException("仪器采样间隔回读异常。");
        return (actual, amperes);
    }
}
