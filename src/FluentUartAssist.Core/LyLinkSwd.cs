using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public sealed record LyLinkTargetInfo(string Model, uint DpId, uint CpuId, uint RamStart, uint RamSize)
{
    public bool HasRamMap => (RamStart & 3) == 0 && RamSize is >= 4 and <= 0x400000 &&
        (RamSize & 3) == 0 && RamStart >= 0x20000000 && (ulong)RamStart + RamSize <= 0x40000000;
    public bool ContainsRam(uint address, int size) => HasRamMap && size > 0 && address >= RamStart &&
        (ulong)address + (uint)size <= (ulong)RamStart + RamSize;
}

/// <summary>CMSIS-DAP v2 AP0. Only the SWD debug port and the AP's address/configuration
/// registers are configured. No MCU memory writes, reset-pin requests or CPU halt commands.</summary>
internal sealed class LyLinkSwd(Func<byte[], byte[]> exchange, int packetSize) : IDisposable
{
    private bool _attached;

    private byte[] Command(byte[] request, int minimum)
    {
        var reply = exchange(request);
        if (reply.Length < minimum || reply[0] != request[0])
            throw new InvalidDataException($"CMSIS-DAP 0x{request[0]:X2} 回复不匹配或不完整。");
        return reply;
    }

    private void Configure(params byte[] request)
    {
        if (Command(request, 2)[1] != 0)
            throw new InvalidOperationException($"SWD 配置 0x{request[0]:X2} 失败。");
    }

    private static void Check(int actual, int count, byte status)
    {
        if (status == 1 && actual == count) return;
        string reason = status switch
        {
            2 => "目标持续返回 WAIT",
            4 => "目标返回 FAULT",
            7 => "目标没有响应",
            _ => $"传输状态 0x{status:X2}"
        };
        throw new IOException($"SWD 读取中断（{reason}，完成 {actual}/{count}）。请检查目标供电、接线和调试占用。");
    }

    private uint Transfer(byte count, bool read, params byte[] body)
    {
        var reply = Command([5, 0, count, .. body], 3);
        Check(reply[1], count, reply[2]);
        if (!read) return 0;
        if (reply.Length < 7) throw new InvalidDataException("SWD 读数长度不足。");
        return BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(3));
    }

    public void Attach(LyLinkTargetInfo expected, int frequency, CancellationToken token)
    {
        if (_attached) throw new InvalidOperationException("调试接口已连接。");
        if (packetSize is < 64 or > 512 || frequency is not (100000 or 500000 or 1000000 or 2000000))
            throw new ArgumentException("调试时钟或 CMSIS-DAP 包长不受支持。");
        if (expected.DpId is 0 or uint.MaxValue || expected.CpuId is 0 or uint.MaxValue ||
            (expected.CpuId >> 24) != 0x41 || !expected.HasRamMap)
            throw new InvalidDataException("目标身份或 SRAM 范围无效，请检查 SWD 接线和目标型号。");
        token.ThrowIfCancellationRequested();
        if (Command([2, 1], 2)[1] != 1) throw new IOException("探针无法连接 SWD，请检查调试器占用。");
        _attached = true;
        Configure([0x11, .. BitConverter.GetBytes(frequency)]);
        Configure(4, 0, 100, 0, 0, 0);
        Configure(0x13, 0);
        // SWJ line selection sequence. This only synchronizes the debug bus.
        byte[] sync = [0x12, 56, 255, 255, 255, 255, 255, 255, 255];
        Configure(sync);
        Configure(0x12, 16, 0x9e, 0xe7);
        Configure(sync);
        Configure(0x12, 8, 0);
        token.ThrowIfCancellationRequested();
        uint id = Transfer(1, true, 2);
        if ((id & 1) == 0 || id != expected.DpId)
            throw new InvalidDataException("SWD 调试端口标识与已识别目标不一致。");
        Configure(8, 0, 30, 0, 0, 0);
        Transfer(2, false, 8, 0, 0, 0, 0, 4, 0, 0, 0, 0x50);
        for (int i = 0; i < 30; i++)
        {
            token.ThrowIfCancellationRequested();
            if (Transfer(1, true, 6) >> 28 == 15)
            {
                if (ReadOne(0xe000ed00) != expected.CpuId)
                    throw new InvalidDataException("CPUID 与探针识别结果不一致，请重新检测目标。");
                return;
            }
            Thread.Sleep(3);
        }
        throw new TimeoutException("目标调试域尚未就绪。");
    }

    private uint ReadOne(uint address) =>
        Transfer(3, true, [1, 0x52, 0, 0, 0x23, 5, .. BitConverter.GetBytes(address), 15]);

    // Callers supply only checked ELF load ranges and selected SRAM words.
    internal void ReadWords(uint address, Span<byte> result, CancellationToken token)
    {
        if (!_attached || (address & 3) != 0 || (result.Length & 3) != 0 || (ulong)address + (uint)result.Length > 0x100000000UL)
            throw new ArgumentException("SWD 读取范围未对齐或无效。");
        while (!result.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int bytes = Math.Min(Math.Min(1024 - (int)(address & 1023), (packetSize - 4) & ~3), result.Length);
            if (bytes == 4) BinaryPrimitives.WriteUInt32LittleEndian(result, ReadOne(address));
            else
            {
                Transfer(2, false, [1, 0x52, 0, 0, 0x23, 5, .. BitConverter.GetBytes(address)]);
                int words = bytes / 4;
                var block = Command([6, 0, (byte)words, (byte)(words >> 8), 15], 4);
                Check(BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(1)), words, block[3]);
                if (block.Length < 4 + bytes) throw new InvalidDataException("SWD 块读取回复不完整。");
                block.AsSpan(4, bytes).CopyTo(result);
            }
            result = result[bytes..];
            address += (uint)bytes;
        }
    }

    public void Dispose()
    {
        if (!_attached) return;
        _attached = false;
        try { Command([3], 2); }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException or InvalidDataException) { }
    }
}
