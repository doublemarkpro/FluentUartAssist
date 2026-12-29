using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace FluentUartAssist.Core;

public sealed record LogicChannel(int Id, string Name, bool Initial, long[] Edges)
{
    public string Label => Name == "" || Name == Id.ToString() ? $"CH{Id}" : $"CH{Id} · {Name}";

    // Index of first transition strictly after sample. Edges hold the first sample at the new level.
    public int After(long sample)
    {
        int pos = Array.BinarySearch(Edges, sample);
        return pos < 0 ? ~pos : pos + 1;
    }

    public long? AdjacentEdge(long sample, bool forward)
    {
        int index = forward ? After(sample) : After(sample - 1) - 1;
        return (uint)index < Edges.Length ? Edges[index] : null;
    }

    public bool High(long sample) => Initial ^ ((After(sample) & 1) != 0);
}

public sealed record LogicCapture(long Rate, long Count, LogicChannel[] Channels, LogicBus[] Buses)
{
    public const int EdgeLimit = 16_000_000;
    public long? TriggerSample { get; init; }
    public double Ms(long sample) => 1000.0 * sample / Rate;
    public LogicChannel Channel(int id) => Channels.FirstOrDefault(c => c.Id == id)
        ?? throw new ArgumentException($"未找到 CH{id}。");

    public static LogicCapture Open(string path, CancellationToken token = default, IProgress<int>? progress = null)
    {
        using var file = File.OpenRead(path);
        if (path.EndsWith(LogicSnapshot.Extension, StringComparison.OrdinalIgnoreCase))
            return LogicSnapshot.Read(file, token);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        return Read(zip, token, progress);
    }

    private static byte[] Metadata(ZipArchiveEntry entry)
    {
        if (entry.Length > 1024 * 1024) throw new InvalidDataException("DSL 元数据过大。");
        using var stream = entry.Open();
        var bytes = new byte[entry.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static LogicCapture Read(ZipArchive zip, CancellationToken token, IProgress<int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var header = zip.GetEntry("header") ?? throw new InvalidDataException("未找到 DSL 文件头。");
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Encoding.UTF8.GetString(Metadata(header)).Split('\n'))
        {
            int split = line.IndexOf('=');
            if (split > 0) fields[line[..split].Trim()] = line[(split + 1)..].Trim();
        }
        long Number(string name) => long.TryParse(fields.GetValueOrDefault(name), out var n) ? n : -1;
        if (Number("version") is not (2 or 3) || Number("device mode") != 0)
            throw new InvalidDataException("请选择 DSView v2/v3 分块数字逻辑采集文件，不支持示波器或旧版交织数据。");
        long count = Number("total samples"), blocks = Number("total blocks"), probes = Number("total probes");
        long rate = Frequency(fields.GetValueOrDefault("samplerate") ?? "");
        if (count <= 0 || blocks is <= 0 or > LogicDsl.MaxBlocks || probes is <= 0 or > 64)
            throw new InvalidDataException("DSL 采集参数无效。");
        int expected = LogicDsl.BlockCount(count, (int)probes);
        // Above the legacy expansion limit, require the exact bounded block layout
        // before inflating anything. Small files may use variable-size v2/v3 blocks.
        if (count * probes > 64_000_000_000)
        {
            if (blocks != expected) throw new InvalidDataException("大型 DSL 的分块数量与样点数不符。");
            int lanes = 0;
            for (int id = 0; id < 64; id++)
            {
                if (zip.GetEntry($"L-{id}/0") == null) continue;
                if (++lanes > probes) throw new InvalidDataException("DSL 通道数超出文件头声明。");
                for (int b = 0; b < blocks; b++)
                {
                    token.ThrowIfCancellationRequested();
                    long samples = Math.Min(LogicDsl.BlockSamples, count - (long)b * LogicDsl.BlockSamples);
                    if (zip.GetEntry($"L-{id}/{b}")?.Length != (samples + 63) / 64 * 8)
                        throw new InvalidDataException($"CH{id} 数据块 {b} 缺失或长度异常。");
                }
            }
            if (lanes != probes) throw new InvalidDataException("DSL 通道数量与数据块不符。");
        }

        var channels = new List<LogicChannel>();
        var buffer = new byte[128 * 1024];
        int budget = EdgeLimit;
        int percent = 0;
        for (int index = 0; index < 64; index++)
        {
            if (zip.GetEntry($"L-{index}/0") == null) continue;
            if (channels.Count >= probes) throw new InvalidDataException("DSL 通道数超出文件头声明。");
            bool initial = false, state = false;
            var edges = new List<long>();
            long pos = 0;
            for (int b = 0; b < blocks; b++)
            {
                var block = zip.GetEntry($"L-{index}/{b}") ?? throw new InvalidDataException($"CH{index} 缺少数据块 {b}。");
                if (block.Length is <= 0 or > 8_000_000_000 || pos >= count || pos + block.Length * 8 > count + 63)
                    throw new InvalidDataException($"CH{index} 数据块长度异常。");
                using var source = block.Open();
                long left = block.Length;
                while (left > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(left, buffer.Length);
                    source.ReadExactly(buffer.AsSpan(0, n));
                    if (pos == 0) state = initial = (buffer[0] & 1) != 0;
                    for (int i = 0; i < n; i += 8)
                    {
                        int bits = Math.Min(n - i, 8) * 8;
                        ulong word = bits == 64 ? BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i)) : 0;
                        if (bits != 64)
                            for (int j = n - 1; j >= i; j--) word = (word << 8) | buffer[j];
                        ulong flips = word ^ ((word << 1) | (state ? 1UL : 0));
                        if (bits < 64) flips &= (1UL << bits) - 1;
                        while (flips != 0)
                        {
                            long time = pos + BitOperations.TrailingZeroCount(flips);
                            if (time >= count) break;
                            if (--budget < 0) throw new InvalidDataException("超过 1600 万次电平跳变，请缩短采集或减少通道。");
                            edges.Add(time);
                            flips &= flips - 1;
                        }
                        state = (word & (1UL << (bits - 1))) != 0;
                        pos += bits;
                    }
                    left -= n;
                }
                int done = (int)((channels.Count * count + Math.Min(count, pos)) * 100 / (count * probes));
                if (done != percent) progress?.Report(percent = done);
            }
            if (pos < count) throw new InvalidDataException($"CH{index} 数据不完整。");
            string name = fields.GetValueOrDefault($"probe{index}")?.Replace("\\\\", "\\") ?? "";
            channels.Add(new(index, name[..Math.Min(name.Length, 80)], initial, edges.ToArray()));
        }
        if (channels.Count != probes) throw new InvalidDataException("DSL 通道数量与数据块不符。");
        var hints = new List<LogicBus>();
        if (zip.GetEntry("decoders") is { Length: <= 1048576 } decoders)
        {
            try
            {
                using var doc = JsonDocument.Parse(Metadata(decoders));
                foreach (var entry in doc.RootElement.EnumerateArray().Take(64))
                {
                    var bus = ReadBus(entry);
                    if (bus != null && bus.Pins.All(pin => channels.Any(c => c.Id == pin)) && !hints.Contains(bus))
                        hints.Add(bus);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                // Optional display/decoder metadata from other DSView versions may be incompatible.
            }
        }
        long trigger = Number("bench trigger");
        if (trigger < 0 && Number("trigger pos") > 0) trigger = Number("trigger pos");
        return new(rate, count, channels.ToArray(), hints.ToArray())
        {
            TriggerSample = trigger >= 0 && trigger < count ? trigger : null
        };
    }

    private static long Frequency(string value)
    {
        var text = value.Replace(" ", "").ToLowerInvariant();
        int split = 0;
        while (split < text.Length && (char.IsAsciiDigit(text[split]) || text[split] == '.')) split++;
        double factor = text[split..] switch { "hz" or "" => 1, "khz" => 1e3, "mhz" => 1e6, "ghz" => 1e9, _ => 0 };
        if (!double.TryParse(text[..split], CultureInfo.InvariantCulture, out var f) || !(f * factor is >= 1 and <= 1e11))
            throw new InvalidDataException("无法识别 DSL 采样率。");
        return (long)Math.Round(f * factor);
    }

    private static LogicBus? ReadBus(JsonElement entry)
    {
        var pins = new Dictionary<string, int>();
        foreach (var group in entry.GetProperty("channel").EnumerateArray())
            foreach (var pin in group.EnumerateObject())
                if (pin.Value.ValueKind == JsonValueKind.Number && pin.Value.TryGetInt32(out int id)) pins[pin.Name] = id;
        int Pin(string key) => pins.GetValueOrDefault(key, -1);
        string Option(string key) => entry.TryGetProperty("options", out var o) && o.TryGetProperty(key, out var item) ? item.ToString() : "";
        int Num(string key, int fallback) => int.TryParse(Option(key), out int n) ? n : fallback;
        return entry.GetProperty("id").GetString()?.Split(':').Last() switch
        {
            "uart" when Pin("rxtx") >= 0 => new(LogicKind.Uart, Pin("rxtx"), Baud: Num("baudrate", 115200),
                Invert: Option("invert") == "yes", Bits: Num("num_data_bits", 8),
                Parity: Option("parity_type") switch { "even" => 1, "odd" => 2, _ => 0 },
                Stops: Num("num_stop_bits", 1), Reverse: Option("bit_order") == "msb-first"),
            "spi" when Pin("clk") >= 0 && (Pin("mosi") >= 0 || Pin("miso") >= 0) && Num("wordsize", 8) == 8 =>
                new(LogicKind.Spi, Pin("clk"), Pin("mosi"), Pin("miso"), Pin("cs"),
                    Mode: 2 * Num("cpol", 0) + Num("cpha", 0), Invert: Option("cs_polarity") == "active-high",
                    Reverse: Option("bitorder") == "lsb-first"),
            "i2c" when Pin("scl") >= 0 && Pin("sda") >= 0 => new(LogicKind.I2c, Pin("scl"), Pin("sda")),
            _ => null
        };
    }
}
