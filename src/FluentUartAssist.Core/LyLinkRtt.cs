using System.Buffers.Binary;

namespace FluentUartAssist.Core;

/// <summary>Read-only inspection of 32-bit SEGGER RTT in a verified SRAM snapshot.
/// Never follow pointers outside the captured memory or change the target's read cursors.</summary>
public sealed record LyLinkRtt(uint Address, int UpChannels, int DownChannels, string Up, string Down)
{
    public static LyLinkRtt Find(byte[] data, uint start, uint? hint = null)
    {
        if ((start & 3) != 0 || start < 0x20000000 || (ulong)start + (uint)data.Length > 0x40000000)
            throw new ArgumentException("读取范围不是有效的 SRAM。");
        LyLinkRtt? match = null;
        for (int i = 0; i <= data.Length - 24; i += 4)
        {
            if (hint != null && hint != start + i || !data.AsSpan(i, 11).SequenceEqual("SEGGER RTT\0"u8)) continue;
            uint U(int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
            uint up = U(i + 16), down = U(i + 20);
            if (up is < 1 or > 64 || down > 64 || i + 24 + (up + down) * 24 > data.Length) continue;
            string? Inspect(int p)
            {
                uint buffer = U(p + 4), n = U(p + 8), write = U(p + 12), read = U(p + 16);
                if (n == 0 && buffer == 0) return "未配置";
                if (buffer < start || n < 2 || (ulong)buffer + n > (ulong)start + (uint)data.Length ||
                    read >= n || write >= n) return null;
                return $"{n:N0} B  ·  待读 {(write + n - read) % n:N0} B";
            }
            var tx = Inspect(i + 24);
            var rx = down == 0 ? "未配置" : Inspect(i + 24 + (int)up * 24);
            if (tx == null || rx == null) continue;
            if (match != null) throw new InvalidDataException("发现多个 RTT 区域，请用同一次构建的 ELF 确认地址。");
            match = new(start + (uint)i, (int)up, (int)down, tx, rx);
        }
        return match ?? throw new InvalidDataException("未找到有效的 RTT 控制块。请确认程序已初始化 RTT，并核对 ELF 和内存范围。");
    }
}
