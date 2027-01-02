using System.Buffers.Binary;

namespace FluentUartAssist.Core;

/// <summary>Read-only AP access. The transport is owned by the caller, the SWD session by this method.</summary>
public static class LyLinkMcuFlashReader
{
    // Reuse target identification without giving the controller an implementation of target writes.
    private sealed class IdentityBus(LyLinkSwd swd, CancellationToken token) : ILyLinkFlashBus
    {
        public uint Read32(uint address)
        {
            Span<byte> bytes = stackalloc byte[4];
            swd.ReadWords(address, bytes, token);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }

        public void Write32(uint address, uint value, int width = 4) =>
            throw new InvalidOperationException("只读会话不允许向目标写入。");

        public void CheckReadable(LyLinkFlashChip chip)
        {
            bool f1 = chip == LyLinkFlashChip.STM32F103RC;
            if (f1 ? (Read32(0x4002201c) & 3) != 0 : (Read32(0x40023c14) & 0xff03) != 0xaa01)
                throw new InvalidOperationException("目标启用了读保护或选项字节状态异常，已停止读取。");
            if (f1 ? (Read32(0x4002200c) & 1) != 0 : (Read32(0x40023c0c) & 0x10000) != 0)
                throw new InvalidOperationException("目标 Flash 忙，请等待擦写任务完成。");
        }
    }

    public static LyLinkMcuFlash Read(LyLinkMcuFlashRange range, LyLinkDapUsb usb, LyLinkTargetInfo expected,
        int clock, Action checkLink, CancellationToken token, Action<int>? bytesRead = null)
        => new(range, ReadParts([range], usb, expected, clock, checkLink, token, bytesRead)[0].Data, $"SWD · {usb.Serial}");

    public static FlashBlock[] ReadParts(LyLinkMcuFlashRange[] parts, LyLinkDapUsb usb, LyLinkTargetInfo expected,
        int clock, Action checkLink, CancellationToken token, Action<int>? bytesRead = null)
    {
        var chip = parts.First().Chip;
        if (parts.Any(r => r.Chip != chip)) throw new InvalidDataException("读取型号不一致。");
        ArgumentNullException.ThrowIfNull(checkLink);
        token.ThrowIfCancellationRequested();
        checkLink();
        using var swd = new LyLinkSwd(usb.Exchange, usb.PacketSize);
        swd.Attach(expected, clock, token);
        var bus = new IdentityBus(swd, token);
        using var identity = new LyLinkStmFlash(bus, chip);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            checkLink();
            identity.Identify(); // also pins 96-bit UID for subsequent checks
            bus.CheckReadable(chip);
        }

        Span<byte> buffer = stackalloc byte[1024];
        long nextGuard = 0;
        int done = 0, since = 16384;
        List<FlashBlock> reads = [];
        foreach (var range in parts)
        {
            // Word-align only the bus transactions. Both ends of Flash are naturally aligned.
            int first = range.Address & ~3, end = (range.End + 3) & ~3;
            var data = new byte[range.Length];
            for (int cursor = first; cursor < end;)
            {
                token.ThrowIfCancellationRequested();
                if (since >= 16384 || Environment.TickCount64 >= nextGuard)
                {
                    Check(); since = 0;
                    nextGuard = Environment.TickCount64 + 250;
                }
                int n = Math.Min(buffer.Length, end - cursor);
                swd.ReadWords((uint)cursor, buffer[..n], token);
                int from = Math.Max(cursor, range.Address), to = Math.Min(cursor + n, range.End);
                buffer.Slice(from - cursor, to - from).CopyTo(data.AsSpan(from - range.Address));
                cursor += n; since += n;
                bytesRead?.Invoke(done + to - range.Address);
            }
            reads.Add(new(range.Address, data));
            done += range.Length;
        }
        Check();
        token.ThrowIfCancellationRequested();
        return [.. reads];
    }

    public static LyLinkMcuFlash Simulate(LyLinkMcuFlashRange range, LyLinkSimFlash memory,
        CancellationToken token, Action<int>? bytesRead = null)
    {
        if (memory.Chip != range.Chip) throw new InvalidDataException("模拟器型号与读取范围不符。");
        var data = new byte[range.Length];
        for (int offset = 0; offset < range.Length; offset += 1024)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(1024, range.Length - offset);
            memory.Bytes.Slice(range.Address - LyLinkFlashImage.FlashBase + offset, count).CopyTo(data.AsSpan(offset));
            bytesRead?.Invoke(offset + count);
        }
        token.ThrowIfCancellationRequested();
        return new(range, data, "模拟 Flash");
    }
}
