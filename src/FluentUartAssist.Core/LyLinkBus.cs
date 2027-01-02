using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

public enum LyLinkBusKind { Scan, Read, Write, Spi }

/// <summary>Capture the exact transfer shown at confirmation. No mutable UI fields are consulted by a poll.</summary>
public sealed class LyLinkBusRequest
{
    private readonly byte[] payload;
    public LyLinkBusKind Kind { get; }
    public int Clock { get; }
    public int Address { get; }
    public int Receive { get; }
    public int Mode { get; }
    public bool NoCs { get; }
    public byte[] Tx => (byte[])payload.Clone();
    public string TxHex { get; }
    public int Padding { get; private init; }
    public string Label => Kind switch
    {
        LyLinkBusKind.Scan => $"地址扫描 · {Clock} kHz",
        LyLinkBusKind.Read => $"读 0x{Address:X2} · {Clock} kHz · {Receive} B",
        LyLinkBusKind.Write => $"写 0x{Address:X2} · {Clock} kHz · {payload.Length} B",
        _ => $"SPI M{Mode} · {Clock} kHz · {(NoCs ? "外部片选" : "自动片选")} · {payload.Length} B"
    };

    private LyLinkBusRequest(LyLinkBusKind kind, int clock, int address = 0, byte[]? tx = null, int receive = 0,
        int mode = 0, bool noCs = false)
    {
        Kind = kind;
        Clock = clock;
        Address = address;
        payload = tx ?? [];
        TxHex = Packet.FormatHex(payload);
        Receive = receive;
        Mode = mode;
        NoCs = noCs;
    }

    public static LyLinkBusRequest Scan(int khz)
    {
        if (khz is < 10 or > 400) throw new ArgumentException("扫描时钟范围为 10–400 kHz。");
        return new(LyLinkBusKind.Scan, khz);
    }

    public static int HexNumber(string text, int max, string label)
    {
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (!uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint number) || number > max)
            throw new ArgumentException($"{label}应为 0x00–0x{max:X2} 之间的十六进制数。");
        return (int)number;
    }

    internal static byte[] HexBytes(string text)
    {
        var packet = Packet.Create(text, WireFormat.Hex, LineEnding.None);
        if (packet.Error != null || packet.Bytes.Length == 0)
            throw new ArgumentException(packet.Error ?? "请填写十六进制数据，字节之间可留空格。");
        return packet.Bytes;
    }

    public static LyLinkBusRequest I2c(string address, int khz, string register, int width, bool little,
        int receive, string? write = null)
    {
        int device = HexNumber(address, 127, "设备地址");
        if (width is < 0 or > 2) throw new ArgumentException("寄存器地址长度应为 0、1 或 2 字节。");
        int value = width == 0 ? 0 : HexNumber(register, width == 1 ? 255 : 65535, "寄存器");
        byte[] prefix = width switch
        {
            0 => [],
            1 => [(byte)value],
            _ when little => [(byte)value, (byte)(value >> 8)],
            _ => [(byte)(value >> 8), (byte)value]
        };
        if (write == null && receive < 1 || write != null && receive != 0)
            throw new ArgumentException("读取长度应为 1–256 字节，写入时读取长度必须为 0。");
        byte[] tx = write == null ? prefix : [.. prefix, .. HexBytes(write)];
        LyLinkClient.ValidateI2c(khz, device, tx.Length, receive);
        return new(write == null ? LyLinkBusKind.Read : LyLinkBusKind.Write, khz, device, tx, receive);
    }

    public static LyLinkBusRequest Spi(string command, int mode, int khz, bool noCs, int dummyCount = 0, string dummy = "FF")
    {
        if (mode is < 0 or > 3 || khz is < 50 or > 4000) throw new ArgumentException("SPI 模式应为 0–3，时钟应为 50–4000 kHz。");
        byte[] data = HexBytes(command);
        if (dummyCount < 0 || dummyCount > LyLinkClient.SpiMaxBytes - data.Length)
            throw new ArgumentException($"命令与填充合计应为 1–{LyLinkClient.SpiMaxBytes} 字节。");
        if (dummyCount > 0)
        {
            int start = data.Length;
            Array.Resize(ref data, start + dummyCount);
            data.AsSpan(start).Fill((byte)HexNumber(dummy, 255, "填充字节"));
        }
        return new(LyLinkBusKind.Spi, khz, tx: data, receive: data.Length, mode: mode, noCs: noCs) { Padding = dummyCount };
    }

    public byte[] Execute(LyLinkClient client) => Kind switch
    {
        LyLinkBusKind.Scan => client.I2cScan(Clock),
        LyLinkBusKind.Spi => client.SpiTransfer(payload, Mode, Clock, NoCs),
        _ => client.I2cTransfer(Address, payload, Receive, Clock)
    };

    /// <summary>Delay after each completed read. No timers queue work, no retry on an ambiguous reply.</summary>
    public async Task RunAsync(LyLinkClient client, string source, int intervalMs, Action<LyLinkBusEntry> accept,
        CancellationToken token, Action? before = null)
    {
        if (intervalMs != 0 && (Kind != LyLinkBusKind.Read || intervalMs is < 50 or > 60_000))
            throw new ArgumentException("只允许连续读取。完成一次读取后等待 50–60000 ms。");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var at = DateTimeOffset.Now;
            long start = Stopwatch.GetTimestamp();
            byte[] rx;
            try
            {
                rx = await Task.Run(() =>
                {
                    before?.Invoke();
                    token.ThrowIfCancellationRequested();
                    return Execute(client);
                }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                string reason = ex is TimeoutException ? "响应超时 · " + ex.Message : ex.Message;
                accept(new(at, source, this, [], Stopwatch.GetElapsedTime(start), reason));
                throw;
            }
            // Keep the reply of an already issued transaction, even when Stop was pressed in flight.
            accept(new(at, source, this, rx, Stopwatch.GetElapsedTime(start), ""));
            if (intervalMs == 0 || token.IsCancellationRequested) return;
            await Task.Delay(intervalMs, token);
        }
    }
}

public sealed record LyLinkBusEntry(DateTimeOffset Time, string Source, LyLinkBusRequest Command, byte[] Rx,
    TimeSpan Elapsed, string Error)
{
    public string RxHex => Packet.FormatHex(Rx);
    public string Status => Error != "" ? Error : Command.Kind switch
    {
        LyLinkBusKind.Scan => $"发现 {Rx.Length} 个设备",
        LyLinkBusKind.Write => "总线已应答",
        _ => $"收到 {Rx.Length} B"
    };

    public static string Csv(IEnumerable<LyLinkBusEntry> items)
    {
        static string Cell(string s)
        {
            if (s.TrimStart() is ['=' or '+' or '-' or '@', ..]) s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        var csv = new StringBuilder("时间,来源,操作,时钟(kHz),地址,模式,片选,TX字节,TX十六进制,RX字节,RX十六进制,结果,耗时(ms)\r\n");
        foreach (var item in items)
        {
            var cmd = item.Command;
            bool spi = cmd.Kind == LyLinkBusKind.Spi;
            csv.AppendLine(string.Join(",", item.Time.ToString("O", CultureInfo.InvariantCulture), Cell(item.Source),
                cmd.Kind, cmd.Clock, cmd.Address == 0 ? "" : $"0x{cmd.Address:X2}", spi ? cmd.Mode.ToString() : "",
                spi ? cmd.NoCs ? "外部" : "自动" : "", cmd.Tx.Length, Cell(cmd.TxHex), item.Rx.Length,
                Cell(item.RxHex), Cell(item.Status), item.Elapsed.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)));
        }
        return csv.ToString();
    }
}

public sealed record LyLinkSpiTemplate(string Name, string Tx, int Mode = 0, int Khz = 1000, bool NoCs = false,
    int Padding = 0, string Dummy = "FF")
{
    public static IReadOnlyList<LyLinkSpiTemplate> Presets { get; } = Array.AsReadOnly(new LyLinkSpiTemplate[]
    {
        new("读 JEDEC ID", "9F", Padding: 3),
        new("读状态寄存器 1", "05", Padding: 1),
        new("读状态寄存器 2", "35", Padding: 1),
        new("读地址 0x000000", "03 00 00 00", Padding: 16),
        new("读 SFDP 文件头", "5A 00 00 00 00", Padding: 8),
        new("回环测试序列", "55 AA 00 FF A5 5A")
    });

    public LyLinkBusRequest Request()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 48 || Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(Tx) || Tx.Length > 2048 || string.IsNullOrWhiteSpace(Dummy) || Dummy.Length > 4)
            throw new ArgumentException("模板名称、命令或填充字节无效。");
        return LyLinkBusRequest.Spi(Tx, Mode, Khz, NoCs, Padding, Dummy);
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string ToJson() { Request(); return JsonSerializer.Serialize(this, Options); }

    public static LyLinkSpiTemplate FromJson(string json)
    {
        if (json.Length > 16384) throw new InvalidDataException("SPI 模板文件过大。");
        var item = JsonSerializer.Deserialize<LyLinkSpiTemplate>(json, Options)
            ?? throw new InvalidDataException("SPI 模板无效。");
        item.Request();
        return item;
    }
}
