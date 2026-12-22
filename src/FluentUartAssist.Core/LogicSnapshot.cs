using System.Runtime.InteropServices;

namespace FluentUartAssist.Core;

// Native stop snapshot. The duration can exceed the DSL reader's uncompressed size limit
// by orders of magnitude. Store the initial levels and sample indices, never a bitmap.
internal static class LogicSnapshot
{
    internal const string Extension = ".fbwave";
    private const ulong Magic = 0x01455641574246; // FBWAVE + version 1, little endian

    public static void Save(string path, LogicCapture capture)
    {
        string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var writer = new BinaryWriter(new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                writer.Write(Magic);
                writer.Write(capture.Rate);
                writer.Write(capture.Count);
                writer.Write(capture.TriggerSample ?? -1);
                writer.Write(capture.Channels.Length);
                foreach (var line in capture.Channels)
                {
                    writer.Write(line.Id);
                    writer.Write(line.Initial);
                    writer.Write(line.Edges.Length);
                    writer.Write(MemoryMarshal.AsBytes(line.Edges.AsSpan()));
                }
            }
            File.Move(part, path);
        }
        finally { File.Delete(part); }
    }

    public static LogicCapture Read(Stream source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt64() != Magic) throw new InvalidDataException("波形快照版本无效。");
        long rate = reader.ReadInt64(), count = reader.ReadInt64(), trigger = reader.ReadInt64();
        int channels = reader.ReadInt32();
        if (!LogicSampling.Rates.Contains(rate) || count is <= 0 or > 1_000_000_000_000_000 ||
            trigger < -1 || trigger >= count || channels is < 1 or > 16)
            throw new InvalidDataException("波形快照采集参数无效。");

        var lines = new LogicChannel[channels];
        int remaining = LogicCapture.EdgeLimit;
        for (int i = 0; i < channels; i++)
        {
            int id = reader.ReadInt32(), level = reader.ReadByte(), n = reader.ReadInt32();
            if (id is < 0 or > 15 || i > 0 && id <= lines[i - 1].Id || level > 1 ||
                n < 0 || n >= count || n > remaining || n * 8L > source.Length - source.Position)
                throw new InvalidDataException("波形快照通道数据无效。");
            remaining -= n;
            var edges = new long[n];
            long last = 0;
            for (int j = 0; j < n; j += 8192)
            {
                token.ThrowIfCancellationRequested();
                var chunk = edges.AsSpan(j, Math.Min(8192, n - j));
                source.ReadExactly(MemoryMarshal.AsBytes(chunk));
                foreach (long sample in chunk)
                {
                    if (sample <= last || sample >= count) throw new InvalidDataException("波形快照跳变位置无效。");
                    last = sample;
                }
            }
            lines[i] = new(id, "", level == 1, edges);
        }
        if (source.Position != source.Length) throw new InvalidDataException("波形快照长度不符。");
        return new(rate, count, lines, []) { TriggerSample = trigger < 0 ? null : trigger };
    }
}
