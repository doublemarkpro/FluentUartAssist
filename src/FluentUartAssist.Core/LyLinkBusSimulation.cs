using System.Buffers.Binary;

namespace FluentUartAssist.Core;

/// <summary>In-memory responses at the same boundary as LyLinkHid.Exchange. No HID or GPIO access.</summary>
public sealed class LyLinkBusSimulation
{
    private readonly Dictionary<byte, byte[]> memory = new()
    {
        [0x48] = new byte[256], [0x50] = new byte[65536], [0x68] = new byte[256]
    };
    private readonly int[] pointers = new int[128];
    public LyLinkClient Client { get; }

    public LyLinkBusSimulation()
    {
        memory[0x48][0] = 0x19;
        memory[0x48][1] = 0x80;
        "FluentBench"u8.CopyTo(memory[0x50]);
        memory[0x68][0x75] = 0x68;
        Client = new(Exchange);
    }

    private byte[] Exchange(byte[] packet) => packet[1] switch
    {
        0x40 => [0x80, 0, 3, 0x48, 0x50, 0x68],
        0x41 => I2c(packet),
        0x42 => Spi(packet.AsSpan(7)),
        _ => throw new InvalidOperationException("模拟外设仅支持 I²C 与 SPI。")
    };

    private byte[] I2c(byte[] packet)
    {
        byte address = packet[2];
        if (!memory.TryGetValue(address, out var registers)) return [0x80, 0, 1, 0, 0];
        var tx = packet.AsSpan(10);
        int rx = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(8));
        int prefix = address == 0x50 ? 2 : 1;
        ref int position = ref pointers[address];
        if (!tx.IsEmpty)
        {
            if (tx.Length < prefix) return [0x80, 0, 2, 0, 0];
            position = prefix == 2 ? BinaryPrimitives.ReadUInt16BigEndian(tx) : tx[0];
            foreach (byte b in tx[prefix..])
            {
                registers[position] = b;
                position = (position + 1) % registers.Length;
            }
        }
        var reply = new byte[5 + rx];
        reply[0] = 0x80;
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(3), (ushort)rx);
        for (int i = 5; i < reply.Length; i++)
        {
            reply[i] = registers[position];
            position = (position + 1) % registers.Length;
        }
        return reply;
    }

    private static byte[] Spi(ReadOnlySpan<byte> tx)
    {
        var reply = new byte[4 + tx.Length];
        reply[0] = 0x80;
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(2), (ushort)tx.Length);
        var rx = reply.AsSpan(4);
        switch (tx[0])
        {
            case 0x9f:
                ReadOnlySpan<byte> id = [0xEF, 0x40, 0x18];
                id[..Math.Min(id.Length, tx.Length - 1)].CopyTo(rx[1..]);
                break;
            case 0x05 or 0x35: break;
            case 0x03 when tx.Length >= 4:
                for (int i = 4; i < tx.Length; i++) rx[i] = (byte)(i - 4 + tx[3]);
                break;
            case 0x5a when tx.Length >= 5:
                ReadOnlySpan<byte> sfdp = [0x53, 0x46, 0x44, 0x50, 0x06, 0x01, 0x00, 0xFF];
                sfdp[..Math.Min(sfdp.Length, tx.Length - 5)].CopyTo(rx[5..]);
                break;
            default:
                tx.CopyTo(rx);
                break;
        }
        return reply;
    }
}
