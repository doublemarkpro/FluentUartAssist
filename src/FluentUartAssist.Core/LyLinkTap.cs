using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public sealed record LyLinkTapFrame(byte[] Data, uint BaudRate, bool Rtt, bool AutoBaud, bool Syncing,
    bool LineError, uint? Cursor, uint Dropped);

public sealed partial class LyLinkClient
{
    /// <summary>Read the probe's active UART/RTT stream without clearing the buffer or switching modes.</summary>
    public LyLinkTapFrame ReadTap(uint? cursor)
    {
        // The cursor-present bit is independent of its value. Zero is valid after a wrap.
        byte[] request = [0x80, 0x15, (byte)(cursor.HasValue ? 0xd0 : 0x90), 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(3), cursor.GetValueOrDefault());
        var reply = Read(request, 9);
        int end = 9 + U16(reply, 2);
        if (end > reply.Length || reply.Length > 512) throw new InvalidDataException("串口旁路数据长度异常。");
        byte flags = reply[8];
        bool packed = (flags & 0x80) != 0;
        uint? next = null;
        uint dropped = 0;
        if (reply.Length != end)
        {
            if (reply.Length != end + 10 || !reply.AsSpan(end, 2).SequenceEqual("T2"u8))
                throw new InvalidDataException("串口旁路游标回复异常。");
            next = U32(reply, end + 2);
            dropped = U32(reply, end + 6);
        }
        else if (cursor.HasValue || packed)
            throw new InvalidDataException("串口旁路游标丢失，请重新开始监听。");

        byte[] data = packed ? UnpackTap(reply.AsSpan(9, end - 9)) : reply[9..end];
        return new(data, U32(reply, 4), (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0,
            (flags & 8) != 0, next, dropped);
    }

    // Each packed T2 block has its own dictionary. Never return a partially decoded block.
    private static byte[] UnpackTap(ReadOnlySpan<byte> block)
    {
        if (block.Length is < 3 or > 480) throw new InvalidDataException("串口旁路压缩块长度异常。");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(block);
        if (length is < 1 or > 1440) throw new InvalidDataException("串口旁路解压长度异常。");
        var data = new byte[length];
        int pos = 2, written = 0;
        while (written < length)
        {
            if (pos >= block.Length) throw new InvalidDataException("串口旁路压缩块缺少标记。");
            byte mask = block[pos++];
            for (int bit = 0; bit < 8 && written < length; bit++)
            {
                if ((mask & (1 << bit)) == 0)
                {
                    if (pos >= block.Length) throw new InvalidDataException("串口旁路压缩数据不完整。");
                    data[written++] = block[pos++];
                    continue;
                }
                if (block.Length - pos < 2) throw new InvalidDataException("串口旁路压缩引用不完整。");
                int token = BinaryPrimitives.ReadUInt16LittleEndian(block[pos..]);
                pos += 2;
                int distance = (token & 0x3ff) + 1, count = (token >> 10) + 3;
                if (distance > written || count > length - written)
                    throw new InvalidDataException("串口旁路压缩引用越界。");
                // A match can overlap its own output, e.g. one byte repeated many times.
                for (int i = 0; i < count; i++)
                {
                    data[written] = data[written - distance];
                    written++;
                }
            }
        }
        if (pos != block.Length) throw new InvalidDataException("串口旁路压缩块尾部存在多余数据。");
        return data;
    }

    /// <summary>Send one explicit user request. Return the acknowledged byte count without retrying.</summary>
    public int SendTap(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(data));
        var ack = Read([0x80, 0x16, (byte)data.Length, (byte)(data.Length >> 8), .. data], 4);
        int sent = U16(ack, 2);
        if (sent > data.Length) throw new InvalidDataException("串口旁路确认的发送长度超过请求长度。");
        return sent;
    }
}
