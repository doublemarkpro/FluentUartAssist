using System.Buffers.Binary;

namespace FluentUartAssist.Core;

internal sealed partial class LyLinkSwd
{
    // The flash bus remains completely separate. This path emits exactly one AP DRW transfer,
    // with byte lanes selected by the low address bits, never a read-modify-write of nearby SRAM.
    internal void WriteCheckedRam(LyLinkMemoryEdit edit, LyLinkTargetInfo current)
    {
        var owner = edit.Owner;
        uint address = edit.Address;
        int width = edit.Width;
        if (!_attached || owner.Simulated || owner.Target != current || width is not (1 or 2 or 4) ||
            address % width != 0 || !current.ContainsRam(address, width))
            throw new InvalidOperationException("SRAM 写入未通过地址或来源核对。");
        LyLinkMemoryAccess.CheckTarget(current);
        byte csw = width switch { 1 => 0x50, 2 => 0x51, _ => 0x52 };
        uint value = width switch
        {
            1 => edit.Bytes[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(edit.Bytes),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(edit.Bytes)
        };
        uint lane = value << (int)((address & 3) * 8);
        Transfer(3, false, [1, csw, 0, 0, 0x23, 5, .. BitConverter.GetBytes(address), 13, .. BitConverter.GetBytes(lane)]);
    }
}

public static class LyLinkMemoryAccess
{
    private sealed class IdentityBus(LyLinkSwd swd, CancellationToken token) : ILyLinkFlashBus
    {
        public uint Read32(uint address)
        {
            Span<byte> bytes = stackalloc byte[4];
            swd.ReadWords(address, bytes, token);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }

        public void Write32(uint address, uint value, int width = 4) =>
            throw new InvalidOperationException("身份核对只允许读取。");
    }

    internal static LyLinkFlashChip CheckTarget(LyLinkTargetInfo target)
    {
        // Only contiguous main SRAM. Reject CCM, bit-band aliases and all peripheral windows.
        if (!target.HasRamMap || target.RamStart != 0x20000000)
            throw new NotSupportedException("未确认主 SRAM 的起点与容量。");
        return ((target.CpuId >> 4) & 0xfff) switch
        {
            0xc23 when target.RamSize <= 48 * 1024 => LyLinkFlashChip.STM32F103RC,
            0xc24 when target.RamSize <= 128 * 1024 => LyLinkFlashChip.STM32F407VE,
            _ => throw new NotSupportedException("仅支持核实后的 STM32F103RC / STM32F407VE 主 SRAM 范围。")
        };
    }

    public static LyLinkMemory Read(LyLinkDapUsb usb, LyLinkTargetInfo target, int clock, Action guard,
        CancellationToken token, Action<int>? progress = null)
    {
        var chip = CheckTarget(target);
        token.ThrowIfCancellationRequested();
        guard();
        using var swd = new LyLinkSwd(usb.Exchange, usb.PacketSize);
        swd.Attach(target, clock, token);
        using var identity = new LyLinkStmFlash(new IdentityBus(swd, token), chip);
        string uid = identity.Identify();
        var data = new byte[target.RamSize];
        long next = Environment.TickCount64 + 300;
        for (int offset = 0; offset < data.Length; offset += 1024)
        {
            token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= next || offset > 0 && offset % 16384 == 0)
            {
                guard();
                identity.Identify();
                next = Environment.TickCount64 + 300;
            }
            int n = Math.Min(1024, data.Length - offset);
            swd.ReadWords(target.RamStart + (uint)offset, data.AsSpan(offset, n), token);
            progress?.Invoke(offset + n);
        }
        token.ThrowIfCancellationRequested();
        guard();
        identity.Identify();
        return new(target, usb.Serial, uid, data);
    }

    public static LyLinkMemory Commit(LyLinkDapUsb usb, LyLinkTargetInfo target, LyLinkMemoryEdit edit,
        int clock, Action guard, CancellationToken token)
    {
        var owner = edit.Owner;
        if (owner.Simulated || owner.Target != target || owner.Serial != usb.Serial || string.IsNullOrEmpty(usb.Serial) ||
            !target.ContainsRam(edit.Address, edit.Width) || !target.ContainsRam(edit.Address & ~3u, 4))
            throw new InvalidOperationException("来源、目标或地址已变化，请重新读取 SRAM。");
        var chip = CheckTarget(target);
        token.ThrowIfCancellationRequested();
        guard();
        using var swd = new LyLinkSwd(usb.Exchange, usb.PacketSize);
        swd.Attach(target, clock, token);
        using var identity = new LyLinkStmFlash(new IdentityBus(swd, CancellationToken.None), chip);
        if (identity.Identify() != owner.Identity) throw new InvalidOperationException("芯片唯一标识已改变，禁止写入旧快照。");
        bool Matches(ReadOnlySpan<byte> expected)
        {
            Span<byte> word = stackalloc byte[4];
            swd.ReadWords(edit.Address & ~3u, word, CancellationToken.None);
            return word.Slice((int)(edit.Address & 3), edit.Width).SequenceEqual(expected);
        }
        guard();
        identity.Identify();
        if (!Matches(owner.Read(edit.Address, edit.Width)))
            throw new InvalidOperationException("原值在确认后发生变化，未写入。请重新读取。");
        token.ThrowIfCancellationRequested();
        try
        {
            swd.WriteCheckedRam(edit, target);
            // Once issued, always check the actual bytes even if the user closes the view.
            bool matched = Matches(edit.Bytes);
            identity.Identify();
            if (!matched) throw new InvalidDataException("目标读回值不同，程序可能正在修改该地址。");
        }
        catch (Exception e)
        {
            throw new IOException("SRAM 写入结果未确认，未重发。请重新读取并核对。 " + e.Message, e);
        }
        return owner.Replace(edit);
    }
}
