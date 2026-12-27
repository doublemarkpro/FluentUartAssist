using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FluentUartAssist.Core;

// Keysight N6705 DLOG. Format reference and notices: packaging/N6705-LICENSE.txt.
public sealed class PowerLog
{
    public required double Interval { get; init; }
    public required int Count { get; init; }
    public required PowerTrace[] Traces { get; init; }
    public double? PlannedSeconds { get; init; }
    public string InstrumentDate { get; init; } = "";
    public int InvalidCount { get; init; }
    public int TrailingBytes { get; init; }
    public double Duration => Count * Interval;
    public bool HasPeaks => Traces[0].HasPeaks;
    public bool NeedsVoltage => Traces.Any(t => t.Unit == "A" && !Traces.Any(v => v.Slot == t.Slot && v.Unit == "V"));
    public int Nearest(double seconds) => (int)Math.Clamp(Math.Round(seconds / Interval), 0, Count - 1);

    public static PowerLog Open(string path, CancellationToken token = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        return Read(file, token);
    }

    internal static XElement ReadHeader(Stream input)
    {
        using var buffer = new MemoryStream();
        ReadOnlySpan<byte> closing = "</dlog>"u8;
        // Read exact bytes; a text reader can buffer part of the first binary sample.
        while (true)
        {
            int next = input.ReadByte();
            if (next < 0 || buffer.Length >= 1024 * 1024) throw new InvalidDataException("未找到完整的 N6705 DLOG 文件头。");
            buffer.WriteByte((byte)next);
            if (next == '>' && buffer.GetBuffer().AsSpan(0, (int)buffer.Length).EndsWith(closing)) break;
        }
        int ch = input.ReadByte();
        while (ch is ' ' or '\t') ch = input.ReadByte();
        if (ch == '\r') ch = input.ReadByte();
        if (ch != '\n' && ch >= 0) input.Position--;
        Span<byte> separator = stackalloc byte[8];
        input.ReadExactly(separator);
        // Some firmware emits option names starting with a digit, illegal in XML.
        string xml = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
        foreach (var tag in new[] { "1ua", "2ua" })
            xml = xml.Replace($"<{tag}>", $"<opt{tag}>").Replace($"</{tag}>", $"</opt{tag}>");
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024
        });
        var root = XElement.Load(reader);
        if (root.Name != "dlog") throw new InvalidDataException("不是 N6705 DLOG 数据。");
        return root;
    }

    internal static PowerLog Read(Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = ReadHeader(input);
        var frame = root.Element("frame") ?? throw new InvalidDataException("缺少采集参数。");
        if (!double.TryParse(frame.Element("tint")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dt)
            || !(dt is >= 1e-12 and <= 86400)) throw new InvalidDataException("采样间隔无效。");
        bool peaks = frame.Element("sense_minmax")?.Value.Trim() switch
        {
            "0" => false, "1" => true, _ => throw new InvalidDataException("无法确定 DLOG 采样列格式。")
        };
        string clock = (frame.Element("date")?.Value ?? "").Trim(' ', '"', '\r', '\n');
        if (DateTime.TryParseExact(clock, "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces, out var time)) clock = time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var descriptors = new List<(int Slot, string Model, string Unit)>();
        var slots = new HashSet<int>();
        foreach (var channel in root.Elements("channel"))
        {
            if (!int.TryParse(channel.Attribute("id")?.Value, out int slot) || slot is < 0 or > 64 || !slots.Add(slot))
                throw new InvalidDataException("槽号无效或重复。");
            string model = channel.Element("ident")?.Element("model")?.Value.Trim() ?? "";
            foreach (var (sense, unit) in new[] { ("sense_volt", "V"), ("sense_curr", "A") })
            {
                var enabled = channel.Element(sense)?.Value.Trim();
                if (enabled == "1") descriptors.Add((slot, model, unit));
                else if (enabled is not ("0" or null)) throw new InvalidDataException("无法识别通道测量配置。");
            }
        }
        if (descriptors.Count is 0 or > 8) throw new InvalidDataException("请选择启用了电压或电流记录的 N6705 文件，最多支持 8 路原始曲线。");
        int width = peaks ? 3 : 1, bytesPerRow = descriptors.Count * width * 4;
        long length = input.Length - input.Position;
        if (length < bytesPerRow) throw new InvalidDataException("没有完整的采样点。");
        if (length > 256L * 1024 * 1024) throw new InvalidDataException("采样数据超过 256 MiB，请先截取较短的记录。");
        int count = (int)(length / bytesPerRow), invalid = 0;
        var columns = Enumerable.Range(0, descriptors.Count * width).Select(_ => new float[count]).ToArray();
        var buf = new byte[4096 * bytesPerRow];
        for (int first = 0; first < count; first += 4096)
        {
            token.ThrowIfCancellationRequested();
            int rows = Math.Min(4096, count - first);
            input.ReadExactly(buf.AsSpan(0, rows * bytesPerRow));
            int offset = 0;
            for (int i = first; i < first + rows; i++)
                foreach (var column in columns)
                {
                    float v = BinaryPrimitives.ReadSingleBigEndian(buf.AsSpan(offset, 4));
                    if (!float.IsFinite(v) || Math.Abs(v) > 1e6f) { v = float.NaN; invalid++; }
                    column[i] = v;
                    offset += 4;
                }
        }
        var traces = descriptors.Select((d, i) => new PowerTrace(d.Slot, d.Model, d.Unit, columns[i * width],
            peaks ? columns[i * width + 1] : null, peaks ? columns[i * width + 2] : null, token)).ToList();
        foreach (var amps in traces.Where(t => t.Unit == "A").ToArray())
            if (traces.Find(t => t.Unit == "V" && t.Slot == amps.Slot) is { } volts)
                traces.Add(PowerTrace.Product(amps, volts, null, token));

        return new()
        {
            Count = count, Interval = dt, Traces = traces.ToArray(), InstrumentDate = clock,
            InvalidCount = invalid, TrailingBytes = (int)(length % bytesPerRow),
            PlannedSeconds = double.TryParse(frame.Element("time")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration)
                && duration > 0 && double.IsFinite(duration) ? duration : null
        };
    }

    public PowerLog WithVoltage(double? volts, CancellationToken token = default)
    {
        if (volts != null && !(volts is > 0 and <= 1_000_000)) throw new ArgumentOutOfRangeException(nameof(volts));
        var curves = Traces.Where(t => t.FixedVoltage == null).ToList();
        if (volts != null)
            foreach (var amps in curves.Where(t => t.Unit == "A").ToArray())
                if (!curves.Any(t => t.Slot == amps.Slot && t.Unit == "V"))
                    curves.Add(PowerTrace.Product(amps, null, volts, token));
        return new PowerLog { Count = Count, Interval = Interval, PlannedSeconds = PlannedSeconds, Traces = curves.ToArray(),
            InstrumentDate = InstrumentDate, InvalidCount = InvalidCount, TrailingBytes = TrailingBytes };
    }

    public PowerMeasurement Measure(PowerTrace trace, int m1, int m2)
    {
        int start = Math.Min(m1, m2), end = Math.Max(m1, m2);
        var values = trace.Summarize(start, end);
        var power = Traces.FirstOrDefault(t => t.Slot == trace.Slot && t.Unit == "W");
        return new(m1, m2, Interval, values, power == trace ? values : power?.Summarize(start, end));
    }

    public void Export(TextWriter output, int start, int end, CancellationToken token = default)
    {
        if (start < 0 || end >= Count || end < start) throw new ArgumentOutOfRangeException(nameof(start));
        var columns = new List<float[]>();
        output.Write("时间 [s]");
        foreach (var t in Traces)
        {
            output.Write($",槽{t.Slot} [{t.Unit}]");
            columns.Add(t.Values);
            if (!t.HasPeaks) continue;
            string label = t.Unit == "W" ? "估算" : "采样";
            output.Write($",槽{t.Slot} [{t.Unit}] {label} min,槽{t.Slot} [{t.Unit}] {label} max");
            columns.Add(t.Lower!); columns.Add(t.Upper!);
        }
        output.WriteLine();
        for (int i = start; i <= end; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            output.Write((i * Interval).ToString("G15", CultureInfo.InvariantCulture));
            foreach (var column in columns)
            {
                output.Write(',');
                if (float.IsFinite(column[i])) output.Write(column[i].ToString("G9", CultureInfo.InvariantCulture));
            }
            output.WriteLine();
        }
    }
}
