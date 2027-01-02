using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public sealed class LyLinkI2cException(byte status) : InvalidOperationException(status switch
{
    1 => "地址无应答 (ADDR NACK)，请核对 7 位地址和接线。",
    2 => "数据无应答 (DATA NACK)，请检查寄存器、写保护及设备忙状态。",
    3 => "I²C 总线错误，请检查 SCL、SDA 及上拉。",
    _ => $"未知 I²C 状态码 0x{status:X2}。"
})
{
    public byte Status { get; } = status;
}

public sealed partial class LyLinkClient
{
    public const int I2cMaxBytes = 256;
    internal static void ValidateI2c(int khz, int address, int send, int receive)
    {
        if (khz is < 10 or > 400) throw new ArgumentOutOfRangeException(nameof(khz), "I²C 时钟范围为 10–400 kHz。");
        if (address is < 0x08 or > 0x77)
            throw new ArgumentOutOfRangeException(nameof(address), "请使用 0x08–0x77 之间的非保留 7 位地址。");
        if (send is < 0 or > I2cMaxBytes || receive is < 0 or > I2cMaxBytes || send + receive == 0)
            throw new ArgumentException($"I²C 收发各限 {I2cMaxBytes} 字节，至少一项不能为空。");
    }

    public byte[] I2cScan(int khz = 100)
    {
        if (khz is < 10 or > 400) throw new ArgumentOutOfRangeException(nameof(khz), "扫描时钟范围为 10–400 kHz。");
        var reply = Read([0x80, 0x40, (byte)khz, (byte)(khz >> 8)], 3);
        if (reply[2] > 112 || reply.Length != reply[2] + 3) throw new InvalidDataException("I²C 扫描应答长度不匹配。");
        var addresses = reply[3..];
        if (addresses.Any(a => a is < 0x08 or > 0x77) || addresses.Distinct().Count() != addresses.Length)
            throw new InvalidDataException("扫描返回了重复或保留地址，请核对调试器固件。");
        Array.Sort(addresses);
        return addresses;
    }

    /// <summary>Write, read or write followed by repeated START and read, in a single HID operation.</summary>
    public byte[] I2cTransfer(int address, byte[] tx, int receive = 0, int khz = 100)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ValidateI2c(khz, address, tx.Length, receive);
        var packet = new byte[10 + tx.Length];
        packet[0] = 0x80;
        packet[1] = 0x41;
        packet[2] = (byte)address;
        packet[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)khz);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), (ushort)tx.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8), (ushort)receive);
        tx.CopyTo(packet, 10);
        var reply = Read(packet, 5);
        int got = U16(reply, 3);
        if (got != reply.Length - 5 || got > receive)
            throw new InvalidDataException("I²C 应答长度异常。");
        if (reply[2] != 0) throw new LyLinkI2cException(reply[2]);
        if (got != receive) throw new InvalidDataException($"I²C 回读不完整，应收 {receive} B，实收 {got} B。");
        return reply[5..];
    }
}
