using System.Buffers.Binary;

namespace FluentUartAssist.Core;

/// <summary>
/// STM32F103RC (PM0075, high density) and STM32F407VE (RM0090, section 3).
/// Use ordinary program/erase commands only. No option writes, mass erase, SRAM code,
/// reset or resume. The user must ensure stable supply and clocks and quiesce watchdogs.
/// </summary>
internal sealed class LyLinkStmFlash(ILyLinkFlashBus bus, LyLinkFlashChip chip) : IDisposable
{
    private const uint Dhcsr = 0xE000EDF0, Halted = 1u << 17, ResetSeen = 1u << 25;
    private const int Flash = 0x08000000;
    private static readonly int[] F4Boundaries = [0, 16, 32, 48, 64, 128, 256, 384, 512];
    private bool F1 => chip == LyLinkFlashChip.STM32F103RC;
    private uint Base => F1 ? 0x40022000u : 0x40023C00u;
    private uint Control => Base + 0x10;
    private uint Status => Base + 0x0C;
    private uint Lock => F1 ? 0x80u : 0x80000000u;
    private uint Busy => F1 ? 1u : 0x10000u;
    private uint Errors => F1 ? 0x14u : 0xF2u;
    private readonly HashSet<LyLinkFlashSector> _pending = [];
    private string? _uid;
    private uint? _cache;
    private bool _started, _active, _relock, _disposed;
    private int _next, _end;

    // DBGMCU identifies a family, not a package. Pin the actual board by 96-bit UID
    // across preview and execution. The caller keeps this value in memory only.
    public string Identify()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Enum.IsDefined(chip)) throw new NotSupportedException("不支持该目标型号。");
        uint cpu = bus.Read32(0xE000ED00);
        uint id = bus.Read32(0xE0042000) & 0xFFF;
        if (cpu >> 24 != 0x41 || ((cpu >> 4) & 0xFFF) != (F1 ? 0xC23 : 0xC24) || id != (F1 ? 0x414 : 0x413))
            throw new InvalidDataException("目标内核或芯片系列与所选型号不符。");
        uint capacity = F1 ? bus.Read32(0x1FFFF7E0) & 0xFFFF : bus.Read32(0x1FFF7A20) >> 16;
        if (capacity != (F1 ? 256 : 512))
            throw new InvalidDataException($"目标容量为 {capacity} KiB，与所选型号不符。");
        uint start = F1 ? 0x1FFFF7E8u : 0x1FFF7A10u;
        uint[] parts = [bus.Read32(start), bus.Read32(start + 4), bus.Read32(start + 8)];
        if (parts.All(p => p is 0 or uint.MaxValue)) throw new InvalidDataException("无法确认目标唯一标识。");
        string uid = $"{parts[0]:X8}{parts[1]:X8}{parts[2]:X8}";
        if (_uid != null && _uid != uid) throw new InvalidDataException("烧录期间目标已更换，已停止。");
        return _uid = uid;
    }

    private bool Valid(LyLinkFlashSector sector)
    {
        int i = sector.Index;
        if (F1) return i is >= 0 and < 128 && sector.Address == Flash + i * 2048 && sector.Size == 2048;
        return i >= 0 && i < F4Boundaries.Length - 1 && sector.Address == Flash + F4Boundaries[i] * 1024 &&
            sector.Size == (F4Boundaries[i + 1] - F4Boundaries[i]) * 1024;
    }

    public void CheckProtection(IReadOnlyList<LyLinkFlashSector> sectors)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new InvalidOperationException("烧录已开始，不能更换擦除计划。");
        _pending.Clear();
        if (sectors.Count == 0 || sectors.Any(s => !Valid(s)) || sectors.Distinct().Count() != sectors.Count)
            throw new InvalidDataException("擦除范围与目标芯片页或扇区布局不符。");
        Identify();
        CheckReady(sectors);
        _pending.UnionWith(sectors);
    }

    private void CheckReady(IEnumerable<LyLinkFlashSector> sectors)
    {
        if ((bus.Read32(Status) & Busy) != 0 || (bus.Read32(Control) & Lock) == 0)
            throw new InvalidOperationException("目标 Flash 忙或未锁定，请结束其他烧录操作后重试。");
        uint writable;
        if (F1)
        {
            if ((bus.Read32(0x40021000) & 3) != 3)
                throw new InvalidOperationException("STM32F1 需先启用 HSI 并等待时钟稳定。");
            if ((bus.Read32(Base + 0x1C) & 3) != 0)
                throw new InvalidOperationException("目标启用了读保护或选项字节异常。");
            writable = bus.Read32(Base + 0x20);
        }
        else
        {
            uint options = bus.Read32(Base + 0x14);
            if ((options & 0xFF03) != 0xAA01) // RDP level 0, OPTLOCK set, no option operation.
                throw new InvalidOperationException("目标存在读保护或选项字节状态异常。");
            writable = options >> 16;
        }
        foreach (var sector in sectors)
        {
            // On high-density F1, WRP31 covers every page from 62 onwards.
            int bit = F1 ? Math.Min(31, sector.Index / 2) : sector.Index;
            if ((writable & (1u << bit)) == 0)
                throw new InvalidOperationException($"0x{sector.Address:X8} 所在区域有写保护，已停止。");
        }
    }

    public void Begin()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started || _pending.Count == 0) throw new InvalidOperationException("未通过烧录前检查或会话已使用。");
        _started = true;
        Identify();
        CheckReady(_pending);
        bus.Write32(Dhcsr, 0xA05F0003);
        long limit = Environment.TickCount64 + 1500;
        while ((bus.Read32(Dhcsr) & Halted) == 0)
        {
            if (Environment.TickCount64 >= limit) throw new TimeoutException("目标内核未能暂停。");
            Thread.Sleep(2);
        }
        Identify();
        CheckReady(_pending);
        CheckHalted();
        if (!F1)
        {
            // RM0090 3.6.4: disable both ART caches before invalidating. Keep them off
            // for backup, erase, programming and verification. Preserve flash latency.
            uint acr = bus.Read32(Base);
            if ((acr & 0x1E00) != 0)
            {
                if ((acr & 0x1800) != 0) throw new InvalidOperationException("Flash 缓存复位状态异常。");
                _cache = acr;
                uint disabled = acr & ~0x600u;
                bus.Write32(Base, disabled);
                if ((bus.Read32(Base) & 0x600) != 0) throw new IOException("Flash 缓存未关闭。");
                bus.Write32(Base, disabled | 0x1800);
                bus.Write32(Base, disabled);
            }
        }
        // Only the main Flash controller key register is accessed. No retries.
        _relock = true;
        bus.Write32(Base + 4, 0x45670123);
        bus.Write32(Base + 4, 0xCDEF89AB);
        if ((bus.Read32(Control) & Lock) != 0) throw new IOException("Flash 控制器未就绪。");
        bus.Write32(Status, Errors | (F1 ? 0x20u : 1u));
        WaitIdle(500, Flash);
        _active = true;
    }

    private void CheckHalted()
    {
        if ((bus.Read32(Dhcsr) & (Halted | ResetSeen)) != Halted)
            throw new IOException("目标已复位或内核运行中，烧录已停止。");
    }

    private void WaitIdle(int timeoutMs, int address)
    {
        long limit = Environment.TickCount64 + timeoutMs;
        uint status;
        while (((status = bus.Read32(Status)) & Busy) != 0)
        {
            if (Environment.TickCount64 >= limit) throw new TimeoutException($"Flash 操作超时，地址 0x{address:X8}，请检查目标状态。");
            Thread.Sleep(2);
        }
        if ((status & Errors) != 0)
            throw new IOException($"Flash 控制器报告错误，地址 0x{address:X8}，状态 0x{status:X8}。");
    }

    private void StartStep()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_active) throw new InvalidOperationException("烧录尚未开始或已中止。");
        _active = false; // A failed step must never be retried on the same session.
        CheckHalted();
    }

    public void Erase(LyLinkFlashSector sector)
    {
        StartStep();
        if (!_pending.Remove(sector)) throw new InvalidOperationException("该区域未获确认或已擦除。");
        Identify();
        WaitIdle(500, sector.Address);
        uint erase = F1 ? 2u : 2u | ((uint)sector.Index << 3);
        bus.Write32(Control, erase);
        if (F1) bus.Write32(Base + 0x14, (uint)sector.Address);
        bus.Write32(Control, erase | (F1 ? 0x40u : 0x10000u));
        WaitIdle(F1 ? 1000 : 7000, sector.Address);
        bus.Write32(Control, 0);
        CheckHalted();
        _next = sector.Address;
        _end = _next + sector.Size;
        _active = true;
    }

    public void Program(int address, byte[] data, CancellationToken token)
    {
        StartStep();
        if ((address & 3) != 0 || data.Length is 0 or > 256 || (data.Length & 3) != 0 ||
            address < _next || address > _end - data.Length)
            throw new InvalidDataException("写入块未对齐、重复或超出当前已擦除区域。");
        token.ThrowIfCancellationRequested();
        // F1 programs one halfword at a time. Use F4 PSIZE=x8, no VPP assumption.
        int width = F1 ? 2 : 1;
        bus.Write32(Control, 1);
        for (int i = 0; i < data.Length; i += width)
        {
            uint value = F1 ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i)) : data[i];
            if (value == (F1 ? 0xFFFFu : 0xFFu)) continue;
            token.ThrowIfCancellationRequested();
            bus.Write32((uint)(address + i), value, width);
            WaitIdle(500, address + i);
        }
        bus.Write32(Control, 0);
        CheckHalted();
        _next = address + data.Length;
        _active = true;
    }

    // A normal caller must observe any relocking failure. Dispose is best-effort
    // cleanup on a failed operation and must not mask the original exception.
    public void Finish()
    {
        _active = false;
        if (!_relock && _cache == null) return;
        Identify(); // Never send a cleanup write to a replacement device.
        if ((bus.Read32(Status) & Busy) != 0) throw new IOException("Flash 仍忙，未能确认重新锁定。");
        if (_relock)
        {
            if ((bus.Read32(Control) & Lock) == 0)
            {
                bus.Write32(Control, 0);
                bus.Write32(Control, Lock);
                if ((bus.Read32(Control) & Lock) == 0) throw new IOException("未能确认 Flash 控制器已锁定。");
            }
            _relock = false;
        }
        // The core may have reset during final readback, even with no caches to restore.
        CheckHalted();
        if (_cache is { } acr)
        {
            bus.Write32(Base, acr);
            if (bus.Read32(Base) != acr) throw new IOException("未能恢复原 Flash 缓存配置。");
            _cache = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { Finish(); }
        catch (Exception) { /* A disconnected or busy target must be checked manually. */ }
        _disposed = true;
    }
}
