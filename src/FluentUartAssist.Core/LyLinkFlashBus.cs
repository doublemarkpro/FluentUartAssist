namespace FluentUartAssist.Core;

internal interface ILyLinkFlashBus
{
    uint Read32(uint address);
    void Write32(uint address, uint value, int width = 4);
}

internal sealed partial class LyLinkSwd
{
    // Never expose raw writes to the variable monitor or to a firmware file.
    internal sealed class FlashBus(LyLinkSwd swd, LyLinkFlashChip chip, Action guard) : ILyLinkFlashBus
    {
        internal LyLinkFlashSector? Current { get; set; }
        internal bool Armed { get; set; }

        public uint Read32(uint address)
        {
            if (!swd._attached || (address & 3) != 0) throw new InvalidOperationException("SWD 未连接或地址未对齐。");
            return swd.ReadOne(address);
        }

        public void Write32(uint address, uint value, int width = 4)
        {
            bool f1 = chip == LyLinkFlashChip.STM32F103RC;
            bool allowed = width == 4 && (address == 0xE000EDF0 && value == 0xA05F0003 ||
                (f1 ? address is 0x40022004 or 0x4002200C or 0x40022010 ||
                      address == 0x40022014 && Current != null && value == Current.Address
                    : address is 0x40023C00 or 0x40023C04 or 0x40023C0C or 0x40023C10));
            if (!allowed && Current is { } sector && width == (f1 ? 2 : 1))
                allowed = address >= sector.Address && address <= sector.End - width &&
                    address % width == 0 && value < (1u << (8 * width));
            if (!Armed || !swd._attached || !allowed)
                throw new InvalidOperationException($"拒绝未授权的烧录写入 0x{address:X8}。");
            guard();
            byte csw = width switch { 1 => 0x50, 2 => 0x51, _ => 0x52 };
            uint lane = value << (int)((address & 3) * 8);
            // One DAP_Transfer: AP CSW, TAR, then a single DRW write, never replayed.
            swd.Transfer(3, false, [1, csw, 0, 0, 0x23, 5, .. BitConverter.GetBytes(address),
                13, .. BitConverter.GetBytes(lane)]);
        }
    }
}
