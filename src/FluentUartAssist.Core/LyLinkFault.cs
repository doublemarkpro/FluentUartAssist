namespace FluentUartAssist.Core;

public sealed record LyLinkFaultFrame(string Stack, uint Address, uint OriginalSp, bool Extended, uint[] Words)
{
    public uint Lr => Words[5];
    public uint Pc => Words[6];
    public uint Xpsr => Words[7];
}

public sealed record LyLinkFaultSnapshot(uint[] Registers, uint Hfsr, uint Cfsr, uint Shcsr,
    uint Mmfar, uint Bfar, uint Dfsr, bool WasHalted, LyLinkFaultFrame? Frame, string FrameNote)
{
    public uint Pc => Registers[15];
    public uint Lr => Registers[14];
    public uint Xpsr => Registers[16];
    public string Exception => (Xpsr & 511) switch
    {
        0 => "线程模式", 2 => "NMI", 3 => "HardFault", 4 => "MemManage",
        5 => "BusFault", 6 => "UsageFault", var n => $"异常号 {n}"
    };

    public IEnumerable<string> Causes()
    {
        if ((Hfsr & (1u << 30)) != 0) yield return "FORCED · 可配置异常升级为 HardFault，继续检查 CFSR。";
        if ((Hfsr & 2) != 0) yield return "VECTTBL · 读取中断向量时发生总线错误。";
        if ((Hfsr & (1u << 31)) != 0) yield return "DEBUGEVT · 调试事件引起异常。";
        foreach (var (bit, text) in Reasons)
            if ((Cfsr & 1u << bit) != 0) yield return text;
        if ((Cfsr & 0x80) != 0) yield return $"MMARVALID · 访存异常地址 0x{Mmfar:X8}";
        if ((Cfsr & 0x8000) != 0) yield return $"BFARVALID · 总线异常地址 0x{Bfar:X8}";
    }

    static readonly (int Bit, string Text)[] Reasons =
    [
        (0, "IACCVIOL · 取指权限异常，检查代码区域和跳转地址。"),
        (1, "DACCVIOL · 数据访问权限异常，检查地址及 MPU 配置。"),
        (3, "MUNSTKERR · 异常返回出栈时触发访问保护。"),
        (4, "MSTKERR · 进入异常压栈时触发访问保护。"),
        (5, "MLSPERR · 浮点上下文延迟保存时触发访问保护。"),
        (8, "IBUSERR · 指令总线错误，检查取指地址。"),
        (9, "PRECISERR · 精确数据总线错误，核对异常帧 PC 处的访存指令。"),
        (10, "IMPRECISERR · 非精确数据总线错误，异常帧 PC 可能已越过出错指令。"),
        (11, "UNSTKERR · 异常返回出栈时发生总线错误。"),
        (12, "STKERR · 进入异常压栈时发生总线错误。"),
        (13, "LSPERR · 延迟保存浮点上下文时发生总线错误。"),
        (16, "UNDEFINSTR · 未定义指令，检查代码及跳转目标。"),
        (17, "INVSTATE · 无效执行状态，检查 Thumb 状态和函数指针。"),
        (18, "INVPC · 异常返回值或返回状态无效。"),
        (19, "NOCP · 协处理器未启用或不存在，检查浮点配置。"),
        (24, "UNALIGNED · 未对齐访问，核对指针与结构体布局。"),
        (25, "DIVBYZERO · 整数除零，检查除数。")
    ];

    // ARMv7-M puts the integer frame first, including on an extended FP stack.
    internal static LyLinkFaultSnapshot Decode(LyLinkTargetInfo target, uint[] regs, uint hfsr, uint cfsr,
        uint shcsr, uint mmfar, uint bfar, uint dfsr, bool wasHalted, Func<uint, uint[]> readFrame)
    {
        if (regs.Length != 19) throw new InvalidDataException("内核寄存器不完整。");
        LyLinkFaultSnapshot Snapshot(string note, LyLinkFaultFrame? frame = null) =>
            new(regs, hfsr, cfsr, shcsr, mmfar, bfar, dfsr, wasHalted, frame, note);
        if ((regs[16] & 511) is < 3 or > 6)
            return Snapshot("当前未处于故障异常处理程序，保留寄存器现场。故障标志可能来自之前的异常。");
        uint lr = regs[14];
        if (lr is not (0xfffffff1 or 0xfffffff9 or 0xfffffffd or 0xffffffe1 or 0xffffffe9 or 0xffffffed))
            return Snapshot("当前 LR 已不是有效 EXC_RETURN，处理程序可能已调用其他函数。");
        if ((cfsr & 0x3838) != 0) return Snapshot("存在压栈、出栈或浮点保存错误，异常帧不可靠。");
        bool psp = (lr & 4) != 0, extended = (lr & 16) == 0;
        if (extended && ((target.CpuId >> 4) & 0xfff) != 0xc24)
            return Snapshot("当前内核与浮点扩展帧不符。");
        uint address = regs[psp ? 18 : 17];
        int size = extended ? 104 : 32;
        if ((address & 3) != 0 || !target.ContainsRam(address, size))
            return Snapshot("异常栈未对齐或超出已确认的 SRAM 范围。");
        uint[] words = readFrame(address);
        if (words.Length != 8) return Snapshot("异常栈读取不完整。");
        bool thread = (lr & 8) != 0;
        if ((words[7] & 0x01000000) == 0 || ((words[7] & 511) == 0) != thread)
            return Snapshot("栈中 xPSR 与预期返回状态不符，处理程序可能已调整 SP。");
        if ((words[7] & 512) != 0) size += 4;
        if (!target.ContainsRam(address, size)) return Snapshot("栈对齐填充超出已知 SRAM。");
        return Snapshot("依据 EXC_RETURN 推断。处理程序修改过栈指针时，请核对原始寄存器。",
            new(psp ? "PSP" : "MSP", address, address + (uint)size, extended, words));
    }

    public static LyLinkFaultSnapshot Example(bool divide)
    {
        uint[] regs = new uint[19];
        regs[13] = regs[17] = 0x2000ffc0;
        regs[14] = 0xfffffffd;
        regs[15] = 0x080001a4;
        regs[16] = 0x01000003;
        regs[18] = 0x20001200;
        return Decode(new("STM32F407VE", 0x2ba01477, 0x410fc241, 0x20000000, 128 * 1024), regs,
            0x40000000, divide ? 0x02000000u : 0x8200u, 0, 0, divide ? 0u : 0x20030000u, 0, false,
            _ => [divide ? 7u : 0x20030000u, 0, 27, 0, 0, 0x08000419, divide ? 0x08000624u : 0x08000516u, 0x21000000]);
    }
}
