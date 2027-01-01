using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkLogicExport { Dsl, Vcd, Samples, Frames }

public static partial class LyLinkLogic
{
    public static LogicCapture Open(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        if (file.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("文件超过 8 MiB，请用完整逻辑分析工作台打开。");
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        long budget = 4 * 1024 * 1024;
        foreach (var entry in zip.Entries)
            if ((budget -= entry.Length) < 0) throw new InvalidDataException("文件展开后过大，请使用逻辑分析工作台。");
        var wave = LogicCapture.Read(zip, token);
        if (wave.Count > 262_144 || wave.Rate > 20_000_000 ||
            !wave.Channels.Select(c => c.Id).SequenceEqual([0, 1, 2, 3]))
            throw new InvalidDataException("此处仅回放 CH0–3、20 MHz 以内、最多 262144 点的四通道 DSL。其他波形请用逻辑分析工作台打开。");
        return wave with { Channels = wave.Channels.Select(c => c with { Name = Pin(c.Id) }).ToArray() };
    }

    public static void Save(string path, LyLinkLogicExport format, LogicCapture wave,
        LogicReport? report = null, IReadOnlyList<LogicFrame>? rows = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (format == LyLinkLogicExport.Dsl)
        {
            LogicDsl.Save(path, wave, new(0, wave.Count), overwrite: true, token: token);
            return;
        }
        bool vcd = format == LyLinkLogicExport.Vcd;
        if (!path.EndsWith(vcd ? ".vcd" : ".csv", StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(format))
            throw new ArgumentException("文件扩展名与导出格式不匹配。");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None), new UTF8Encoding(!vcd)))
            {
                if (format == LyLinkLogicExport.Frames)
                {
                    if (report == null || rows == null) throw new ArgumentException("请先解码并选择要导出的帧。");
                    report.WriteCsv(writer, rows, WireDisplay.Default, token);
                }
                else WriteWave(writer, wave, vcd, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    private static void WriteWave(TextWriter writer, LogicCapture wave, bool vcd, CancellationToken token)
    {
        if (vcd)
        {
            writer.WriteLine("$timescale 1 ps $end\n$scope module LY_Link $end");
            for (int i = 0; i < 4; i++) writer.WriteLine($"$var wire 1 {(char)('a' + i)} CH{i}_{Pin(i)} $end");
            writer.WriteLine("$upscope $end\n$enddefinitions $end");
        }
        else writer.WriteLine("sample,seconds,CH0_DIO,CH1_CLK,CH2_RX,CH3_TX,trigger");
        int[] next = new int[4];
        int[] states = wave.Channels.Select(c => c.Initial ? 1 : 0).ToArray();
        // Round absolute timestamps independently to avoid accumulated clock drift.
        long Ps(long i) => (i * 1_000_000_000_000L + wave.Rate / 2) / wave.Rate;
        for (long t = 0; t < wave.Count; t++)
        {
            if ((t & 1023) == 0) token.ThrowIfCancellationRequested();
            bool stamped = false;
            for (int ch = 0; ch < 4; ch++)
            {
                var edges = wave.Channels[ch].Edges;
                if (next[ch] < edges.Length && edges[next[ch]] == t)
                {
                    states[ch] ^= 1;
                    next[ch]++;
                }
                else if (t != 0) continue;
                if (!vcd) continue;
                if (!stamped) writer.WriteLine($"#{Ps(t)}");
                stamped = true;
                writer.WriteLine($"{states[ch]}{(char)('a' + ch)}");
            }
            if (!vcd)
            {
                var time = (t / (double)wave.Rate).ToString("0.############", CultureInfo.InvariantCulture);
                writer.WriteLine($"{t},{time},{states[0]},{states[1]},{states[2]},{states[3]},{(wave.TriggerSample == t ? 1 : 0)}");
            }
        }
        if (vcd) writer.WriteLine($"#{Ps(wave.Count)}");
    }

    public static LogicPlan DefaultPlan(LogicKind kind) => kind switch
    {
        LogicKind.Uart => new([new(kind, 2), new(kind, 3)], Tx: 3, Rx: 2),
        LogicKind.Spi => new([new(kind, 1, 0, 2, 3)]),
        LogicKind.I2c => new([new(kind, 1, 0)]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Generate real signal transitions and pass them through the same unpacker and decoder as a device.</summary>
    public static LogicCapture Example(LogicKind kind)
    {
        const int rate = 1_843_200, count = 8192;
        int start = 512;
        var raw = new byte[count];
        int trigger;
        if (kind == LogicKind.Spi)
        {
            Array.Fill(raw, (byte)8);
            trigger = start;
            foreach ((int mosi, int miso) in new[] { (0x9F, 0), (0, 0xEF), (0, 0x40), (0, 0x18) })
                for (int i = 7; i >= 0; i--)
                {
                    int data = ((mosi >> i) & 1) | (((miso >> i) & 1) << 2);
                    Array.Fill(raw, (byte)data, start, 64);
                    Array.Fill(raw, (byte)(data | 2), start + 16, 32);
                    start += 64;
                }
            Array.Copy(raw, trigger, raw, trigger + 3584, start - trigger);
        }
        else
        {
            Array.Fill(raw, (byte)15);
            void Uart(int ch, int pos, string text)
            {
                foreach (char c in text)
                    for (int bit = 0; bit < 10; bit++, pos += 16)
                        if ((((c << 1) | 512) & (1 << bit)) == 0)
                            for (int offset = 0; offset < 16; offset++) raw[pos + offset] &= (byte)~(1 << ch);
            }
            Uart(3, start, "READ TEMP\r\n");
            Uart(2, 3350, "25.4 C\r\n");
            Uart(3, 5400, "PING\r\n");
            Uart(2, 6800, "OK\r\n");
            int busStart = start = 2304;
            void State(int v, int n)
            {
                for (int i = 0; i < n; i++, start++) raw[start] = (byte)((raw[start] & 12) | v);
            }
            State(2, 14);
            foreach (int value in new[] { 0x90, 0x01, 0x19 })
                for (int i = 7; i >= -1; i--)
                {
                    int data = i < 0 ? 0 : value >> i & 1;
                    State(data, 12); State(data | 2, 12); State(data, 6);
                }
            State(0, 10); State(2, 10);
            trigger = kind == LogicKind.I2c ? busStart : 512;
        }
        var packed = new byte[count / 2];
        for (int i = 0; i < packed.Length; i++) packed[i] = (byte)(raw[2 * i] | raw[2 * i + 1] << 4);
        return Unpack(packed, 0, count, rate, trigger);
    }
}
