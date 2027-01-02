using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

// A saved plan never contains the selected adapter, output permissions or automatic startup.
public sealed record LyLinkBusStep(string Name, int Clock, string Address, int RegisterFormat, string Register,
    int Length, string Tx, int Mode, bool NoCs, int Padding, string Dummy, string Expected)
{
    public LyLinkBusRequest Build(bool spi)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 40 || Name.Any(char.IsControl) ||
            Expected == null || Expected.Length > 2048 || Tx == null || Address == null || Register == null ||
            Dummy == null || Register.Length > 6 || Address.Length > 4 || Dummy.Length > 4 || Tx.Length > 2048)
            throw new ArgumentException("请检查名称、寄存器和指令内容。");
        if (spi ? Address != "" || Register != "" || RegisterFormat != 0 || Length != 0 :
            Tx.Length != 0 || RegisterFormat is < 0 or > 3 || NoCs || Mode != 0 || Padding != 0)
            throw new ArgumentException("方案格式与总线不匹配。");
        var request = spi ? LyLinkBusRequest.Spi(Tx, Mode, Clock, NoCs, Padding, Dummy) :
            LyLinkBusRequest.I2c(Address, Clock, Register, Math.Min(RegisterFormat, 2), RegisterFormat == 3, Length);
        if (Expected.Trim().Length > 0 && LyLinkBusRequest.HexBytes(Expected).Length != request.Receive)
            throw new ArgumentException($"「{Name}」的预期回复需包含完整的 {request.Receive} 个字节。");
        return request;
    }

    public static void AcceptChecked(LyLinkBusEntry entry, ReadOnlySpan<byte> expected, string name,
        Action<LyLinkBusEntry> accept)
    {
        if (entry.Error == "")
        {
            try { Check(expected, entry.Rx, name); }
            catch (InvalidDataException ex)
            {
                accept(entry with { Error = ex.Message });
                throw;
            }
        }
        accept(entry);
    }

    public static void Check(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string step)
    {
        if (expected.IsEmpty) return;
        if (actual.Length != expected.Length) throw new InvalidDataException($"「{step}」回复长度不符，已停止。");
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i])
                throw new InvalidDataException($"「{step}」第 {i + 1} 字节不符，预期 {expected[i]:X2}，收到 {actual[i]:X2}。已停止，未重发。");
    }
}

public sealed record LyLinkBusPlan(string Format, bool Spi, int DelayMs, LyLinkBusStep[] Steps)
{
    public const string Version = "FluentBench-Bus-1";
    public const int Limit = 32;
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 6
    };

    public void Validate(bool spi)
    {
        if (Format != Version || Spi != spi || Steps is not { Length: >= 1 and <= Limit } ||
            Steps.Any(s => s == null) || DelayMs is < 50 or > 60000)
            throw new InvalidDataException("请选择同一种总线的方案，含 1–32 条指令，间隔 50–60000 ms。");
        foreach (var step in Steps) step.Build(spi);
    }

    public string ToJson()
    {
        Validate(Spi);
        return JsonSerializer.Serialize(this, Options);
    }

    public static LyLinkBusPlan Parse(string content, bool spi)
    {
        if (content.Length > 1024 * 1024) throw new InvalidDataException("方案文件过大。");
        var plan = JsonSerializer.Deserialize<LyLinkBusPlan>(content, Options) ?? throw new InvalidDataException("方案内容为空。");
        plan.Validate(spi);
        return plan;
    }

    public async Task RunAsync(LyLinkClient client, string source, bool loop, Action<LyLinkBusEntry> accept,
        CancellationToken token, Action? before = null)
    {
        Validate(Spi);
        var instructions = Steps.Select(s => (s.Name, Cmd: s.Build(Spi),
            Expected: string.IsNullOrWhiteSpace(s.Expected) ? [] : LyLinkBusRequest.HexBytes(s.Expected))).ToArray();
        do
        {
            foreach (var item in instructions)
            {
                token.ThrowIfCancellationRequested();
                await item.Cmd.RunAsync(client, source, 0,
                    e => LyLinkBusStep.AcceptChecked(e, item.Expected, item.Name, accept), token, before);
                token.ThrowIfCancellationRequested();
            }
            if (!loop) return;
            await Task.Delay(DelayMs, token);
        } while (!token.IsCancellationRequested);
    }
}

public static class LyLinkBusAnalysis
{
    public static bool SameTransfer(LyLinkBusEntry a, LyLinkBusEntry b) =>
        a.Source == b.Source && a.Command.Kind == b.Command.Kind && a.Command.Clock == b.Command.Clock &&
        a.Command.Address == b.Command.Address && a.Command.Mode == b.Command.Mode &&
        a.Command.NoCs == b.Command.NoCs && a.Command.TxHex == b.Command.TxHex && a.Command.Receive == b.Command.Receive;

    public static int AddressFromByte(string hex)
    {
        int a = LyLinkBusRequest.HexNumber(hex, 255, "8 位地址") >> 1;
        if (a is < 8 or > 0x77) throw new ArgumentException("此地址已保留。");
        return a;
    }

    public static string AddressPair(string hex)
    {
        int a = LyLinkBusRequest.HexNumber(hex, 0x77, "7 位地址");
        if (a < 8) throw new ArgumentException("此地址已保留。");
        return $"7 位  0x{a:X2}     写  0x{a * 2:X2}     读  0x{a * 2 + 1:X2}";
    }

    // CRC-8/SMBUS (poly 07, init 00) over the specified bytes only.
    public static byte Crc8(ReadOnlySpan<byte> bytes)
    {
        int crc = 0;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = ((crc << 1) ^ ((crc & 128) != 0 ? 7 : 0)) & 255;
        }
        return (byte)crc;
    }

    public static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        int crc = 0xffff;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xa001 : 0);
        }
        return (ushort)crc;
    }
}
