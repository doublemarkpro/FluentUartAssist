using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public sealed partial class LyLinkClient
{
    // One 512-byte LY-Link packet includes vendor command, flags, rate and TX count.
    public const int SpiMaxBytes = 505;

    /// <summary>One full-duplex transaction. Never split a frame across chip-select intervals.</summary>
    public byte[] SpiTransfer(byte[] tx, int mode = 0, int khz = 1000, bool noCs = false)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if (tx.Length is < 1 or > SpiMaxBytes) throw new ArgumentException($"单次 SPI 传输需要 1–{SpiMaxBytes} 字节。");
        if (mode is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(mode), "SPI 模式应为 0–3。");
        if (khz is < 50 or > 4000) throw new ArgumentOutOfRangeException(nameof(khz), "SPI 时钟范围为 50–4000 kHz。");
        byte[] packet = new byte[7 + tx.Length];
        packet[0] = 0x80;
        packet[1] = 0x42;
        packet[2] = (byte)(mode | (noCs ? 8 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(3), (ushort)khz);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(5), (ushort)tx.Length);
        tx.CopyTo(packet, 7);
        var reply = Read(packet, 4);
        int got = U16(reply, 2);
        if (got != tx.Length || reply.Length != 4 + got)
            throw new InvalidDataException($"SPI 收发长度不符，发送 {tx.Length} B，调试器声明 {got} B，收到 {reply.Length - 4} B。");
        return reply[4..];
    }
}
