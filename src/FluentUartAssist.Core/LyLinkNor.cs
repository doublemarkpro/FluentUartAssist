using System.Diagnostics;

namespace FluentUartAssist.Core;

public sealed record LyLinkNorPart(int Jedec, int Capacity)
{
    public override string ToString() => $"W25Q{Capacity / 131072}   ·   {Capacity / 1048576} MiB   ·   {Jedec:X6}";

    public void Validate(int offset, int count)
    {
        if (offset < 0 || count < 1 || (long)offset + count > Capacity)
            throw new InvalidDataException($"地址范围应在 0x000000 到 0x{Capacity - 1:X6} 之间。");
    }
}

/// <summary>24-bit, 4 KiB sector Winbond SPI NOR. A transfer has a single, hardware-managed CS interval.</summary>
public sealed class LyLinkNor(Func<byte[], byte[]> transfer)
{
    public const int Sector = 4096;
    const int Page = 256;

    byte[] Tx(params byte[] command)
    {
        var result = transfer(command);
        if (result.Length != command.Length) throw new IOException("SPI 返回的数据长度不匹配。");
        return result;
    }

    public LyLinkNorPart Identify()
    {
        var id = Tx(0x9F, 0, 0, 0);
        if (id[1] != 0xEF || id[2] != 0x40 || id[3] is < 0x15 or > 0x18)
            throw new NotSupportedException($"JEDEC {Convert.ToHexString(id.AsSpan(1))} 未支持。请核对接线和供电。支持 EF4015–EF4018。");
        return new(0xEF4000 | id[3], 1 << id[3]);
    }

    public byte[] Status(LyLinkNorPart part)
    {
        if (Identify() != part) throw new IOException("芯片标识已变化，请重新识别。");
        return [Tx(0x05, 0)[1], Tx(0x35, 0)[1], Tx(0x15, 0)[1]];
    }

    void Check(LyLinkNorPart part)
    {
        if (Identify() != part) throw new IOException("芯片标识已变化，请重新识别并备份。");
        if ((Tx(5, 0)[1] & 1) != 0) throw new IOException("芯片正忙，请稍后重新识别。");
    }

    static byte[] Address(byte op, int offset, int size = 0)
    {
        byte[] b = new byte[4 + size];
        b[0] = op; b[1] = (byte)(offset >> 16); b[2] = (byte)(offset >> 8); b[3] = (byte)offset;
        return b;
    }

    public byte[] Read(LyLinkNorPart part, int offset, int count, CancellationToken stop, Action<int>? progress = null)
    {
        Check(part);
        part.Validate(offset, count);
        var data = new byte[count];
        for (int n = 0; n < count;)
        {
            stop.ThrowIfCancellationRequested();
            int len = Math.Min(240, count - n);
            Tx(Address(3, offset + n, len)).AsSpan(4).CopyTo(data.AsSpan(n));
            n += len;
            progress?.Invoke(n);
        }
        Check(part);
        return data;
    }

    void Change(byte[] command)
    {
        Tx(6);
        try
        {
            if ((Tx(5, 0)[1] & 3) != 2) throw new IOException("未确认写使能。");
            Tx(command);
            var timer = Stopwatch.StartNew();
            while (true)
            {
                byte status = Tx(5, 0)[1];
                if ((status & 1) == 0)
                {
                    if ((status & 2) != 0) throw new IOException("芯片未接受操作。");
                    return;
                }
                if (timer.ElapsedMilliseconds > 5000) throw new TimeoutException("芯片忙超时，请检查并回读整个扇区。");
                Thread.Sleep(2);
            }
        }
        catch
        {
            try { Tx(4); } catch { }
            throw;
        }
    }

    public static void Compare(int offset, byte[] expected, byte[] actual)
    {
        if (expected.Length != actual.Length) throw new IOException("回读长度不一致。");
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] != actual[i])
                throw new IOException($"0x{offset + i:X6} 不一致，预期 {expected[i]:X2}，读到 {actual[i]:X2}。");
    }

    // The entire previously saved, aligned range must match before any erase.
    public int Program(LyLinkNorPart part, int offset, byte[] desired, int savedAt, byte[] saved,
        CancellationToken stop, Action<int>? progress = null)
    {
        part.Validate(offset, desired.Length);
        int first = offset & -Sector;
        int end = (offset + desired.Length + Sector - 1) & -Sector;
        if (savedAt != first || saved.Length != end - first) throw new InvalidDataException("需先完整备份所有受影响的扇区。");
        Compare(first, saved, Read(part, first, saved.Length, stop));
        var next = saved.ToArray();
        desired.CopyTo(next, offset - first);
        int erased = 0;
        for (int p = 0; p < next.Length; p += Sector)
        {
            stop.ThrowIfCancellationRequested();
            int address = first + p;
            if (!next.AsSpan(p, Sector).SequenceEqual(saved.AsSpan(p, Sector)))
            {
                Compare(address, saved[p..(p + Sector)], Read(part, address, Sector, stop));
                if ((Tx(5, 0)[1] & 0x1C) != 0) throw new IOException("检测到写保护，未尝试修改保护寄存器。");
                stop.ThrowIfCancellationRequested();
                // Finish restoring and checking this sector before honoring a cancellation.
                try
                {
                    Change(Address(0x20, address));
                    erased++;
                    for (int j = 0; j < Sector; j += Page)
                    {
                        var slice = next.AsSpan(p + j, Page);
                        if (!slice.ContainsAnyExcept((byte)0xFF)) continue;
                        var cmd = Address(2, address + j, Page);
                        slice.CopyTo(cmd.AsSpan(4)); Change(cmd);
                    }
                    Compare(address, next[p..(p + Sector)], Read(part, address, Sector, CancellationToken.None));
                }
                catch (Exception e) { throw new IOException($"扇区 0x{address:X6} 未确认完整，请保留备份。{e.Message}", e); }
            }
            progress?.Invoke(p + Sector);
        }
        return erased;
    }
}

/// <summary>Separate in-memory chip, never connected to a transport.</summary>
public sealed class LyLinkNorSample
{
    readonly byte[] data = new byte[1 << 21];
    bool enabled;

    public LyLinkNorSample()
    {
        data.AsSpan().Fill(255);
        for (int i = 0; i < 8192; i++) data[i] = (byte)(i * 19 + 3);
    }

    public byte[] Exchange(byte[] command)
    {
        var result = new byte[command.Length];
        int offset = command.Length < 4 ? 0 : (command[1] << 16) | (command[2] << 8) | command[3];
        switch (command[0])
        {
            case 0x9F: return [0, 0xEF, 0x40, 0x15];
            case 5: result[1] = enabled ? (byte)2 : (byte)0; break;
            case 0x35: case 0x15: break;
            case 6: enabled = true; break;
            case 4: enabled = false; break;
            case 3: data.AsSpan(offset, result.Length - 4).CopyTo(result.AsSpan(4)); break;
            case 0x20 when enabled && offset % LyLinkNor.Sector == 0:
                data.AsSpan(offset, LyLinkNor.Sector).Fill(255); enabled = false; break;
            case 2 when enabled && offset % 256 == 0 && result.Length == 260:
                for (int i = 4; i < command.Length; i++) data[offset + i - 4] &= command[i];
                enabled = false; break;
            default: throw new InvalidDataException("无效的模拟 Flash 指令。");
        }
        return result;
    }
}
