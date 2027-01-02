namespace FluentUartAssist.Core;

internal sealed partial class LyLinkSwd
{
    internal sealed class FaultBus(LyLinkSwd swd) : ILyLinkFlashBus
    {
        public uint Read32(uint address)
        {
            if (!swd._attached || (address & 3) != 0)
                throw new InvalidOperationException("调试连接无效或地址未对齐。");
            return swd.ReadOne(address);
        }

        // DCRSR selections are strictly reads. Never write DCRDR, target RAM or Flash.
        public void Write32(uint address, uint value, int width = 4)
        {
            bool valid = address switch
            {
                0xe000edf0 => value is 0xa05f0003 or 0xa05f0001 or 0xa05f0000,
                0xe000edf4 => value <= 18,
                _ => false
            };
            if (!valid || !swd._attached || width != 4)
                throw new InvalidOperationException("拒绝异常分析范围外的调试写入。");
            swd.Transfer(3, false, [1, 0x52, 0, 0, 0x23, 5, .. BitConverter.GetBytes(address),
                13, .. BitConverter.GetBytes(value)]);
        }
    }
}

public static class LyLinkFaultCapture
{
    const uint Dhcsr = 0xe000edf0, Halted = 1u << 17, Ready = 1u << 16, Reset = 1u << 25;

    public static LyLinkFlashChip Chip(LyLinkTargetInfo target) => ((target.CpuId >> 4) & 0xfff) switch
    {
        0xc23 => LyLinkFlashChip.STM32F103RC,
        0xc24 => LyLinkFlashChip.STM32F407VE,
        _ => throw new NotSupportedException("异常分析支持 STM32F103RC、STM32F407VE，请核对目标。")
    };

    public static LyLinkFaultSnapshot Inspect(LyLinkDapUsb usb, LyLinkTargetInfo target,
        int speed, Action checkLink, LyLinkFaultImage? image, CancellationToken token)
    {
        checkLink();
        var chip = Chip(target);
        bool f1 = chip == LyLinkFlashChip.STM32F103RC;
        int ram = (f1 ? 48 : 128) * 1024;
        if (target.RamStart != 0x20000000 || !target.HasRamMap)
            throw new InvalidDataException("无法验证异常栈所在的 SRAM 范围。");
        target = target with { RamSize = Math.Min(target.RamSize, (uint)ram) };
        using var swd = new LyLinkSwd(usb.Exchange, usb.PacketSize);
        swd.Attach(target, speed, token);
        var bus = new LyLinkSwd.FaultBus(swd);
        using var identity = new LyLinkStmFlash(bus, chip);
        void Guard()
        {
            checkLink();
            identity.Identify();
            if (f1 ? (bus.Read32(0x4002201c) & 3) != 0 : (bus.Read32(0x40023c14) & 0xff03) != 0xaa01)
                throw new InvalidOperationException("读保护或选项字节异常，停止分析。");
            if (f1 ? (bus.Read32(0x4002200c) & 1) != 0 : (bus.Read32(0x40023c0c) & 0x10000) != 0)
                throw new InvalidOperationException("目标 Flash 忙，请等待写入任务结束。");
        }
        Guard();
        if (image != null)
        {
            image.Verify(f1 ? 256 : 512, (address, buffer) => swd.ReadWords(address, buffer, token),
                () => { token.ThrowIfCancellationRequested(); Guard(); });
        }
        token.ThrowIfCancellationRequested();
        return InspectCore(bus, target, Guard, token);
    }

    internal static LyLinkFaultSnapshot InspectCore(ILyLinkFlashBus bus, LyLinkTargetInfo target,
        Action guard, CancellationToken token)
    {
        guard();
        uint state = bus.Read32(Dhcsr);
        bool halted = (state & Halted) != 0;
        if ((state & (1u << 19)) != 0 || !halted && (state & 0xe) != 0)
            throw new InvalidOperationException("目标锁死或已有调试控制请求，请先在外部调试器检查。");
        token.ThrowIfCancellationRequested();
        void Wait(bool pause, bool register = false)
        {
            for (int retry = 0; retry < 40; retry++)
            {
                uint now = bus.Read32(Dhcsr);
                if ((now & Reset) != 0) throw new IOException("分析期间目标已复位。");
                if (((now & Halted) != 0) == pause && (!register || (now & Ready) != 0)) return;
                Thread.Sleep(1);
            }
            throw new TimeoutException("等待目标调试状态超时。");
        }
        try
        {
            if (!halted) bus.Write32(Dhcsr, 0xa05f0003);
            Wait(true);
            // Read sticky fault flags without clearing them. Capture DFSR before selecting core registers.
            uint dfsr = bus.Read32(0xe000ed30), hfsr = bus.Read32(0xe000ed2c), cfsr = bus.Read32(0xe000ed28);
            uint shcsr = bus.Read32(0xe000ed24), mmfar = bus.Read32(0xe000ed34), bfar = bus.Read32(0xe000ed38);
            uint[] regs = new uint[19];
            for (uint i = 0; i < regs.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                bus.Write32(0xe000edf4, i);
                Wait(true, true);
                regs[i] = bus.Read32(0xe000edf8);
            }
            var snapshot = LyLinkFaultSnapshot.Decode(target, regs, hfsr, cfsr, shcsr, mmfar, bfar, dfsr, halted,
                address => Enumerable.Range(0, 8).Select(i => bus.Read32(address + (uint)i * 4)).ToArray());
            Wait(true);
            return snapshot;
        }
        finally
        {
            // A failed halt acknowledgement can still mean a halted CPU. Recovery ignores user cancellation.
            if (!halted)
            {
                try
                {
                    guard();
                    uint status = bus.Read32(Dhcsr);
                    if ((status & Reset) != 0) throw new IOException("目标复位，无法确认停核现场。");
                    if ((status & (Halted | 2)) != 0)
                    {
                        bus.Write32(Dhcsr, 0xa05f0001);
                        Wait(false);
                    }
                    if ((state & 1) == 0 && (status & 1) != 0) bus.Write32(Dhcsr, 0xa05f0000);
                }
                catch (Exception ex)
                {
                    throw new IOException("无法确认内核恢复运行，请用调试器核对目标状态。" + ex.Message, ex);
                }
            }
        }
    }
}
