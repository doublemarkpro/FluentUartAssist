using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public enum LyLinkGpioMode { Floating, PullUp, PullDown, PushPullLow, PushPullHigh, OpenDrainLow, OpenDrainHigh }

public sealed record LyLinkPwmSignal(bool HasSignal, bool High, double FrequencyHz, int DutyPermille,
    uint HighMicroseconds, uint PeriodMicroseconds);

public sealed record LyLinkPwmOutput(int RequestedHz, int DutyPermille, uint ActualHz);

public sealed partial class LyLinkClient
{
    public byte ReadGpioPins() => (byte)(Read([0x80, 0x48, 0], 3)[2] & 15);

    public byte SetGpioMode(int pin, LyLinkGpioMode mode)
    {
        LyLinkPinSession.ValidatePin(pin);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return (byte)(Read([0x80, 0x48, 1, (byte)pin, (byte)mode], 3)[2] & 15);
    }

    public byte PulseGpio(int pin, bool high, int milliseconds)
    {
        LyLinkPinSession.ValidatePin(pin);
        if (milliseconds is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        return (byte)(Read([0x80, 0x48, 2, (byte)pin, high ? (byte)1 : (byte)0,
            (byte)milliseconds, (byte)(milliseconds >> 8)], 3)[2] & 15);
    }

    public void RestoreGpio() => Read([0x80, 0x48, 3], 2);

    public uint SetPinPwm(int pin, bool enable, int hz, int dutyPermille)
    {
        LyLinkPinSession.ValidateOutput(pin, hz, dutyPermille);
        byte[] command = [0x80, 0x49, (byte)pin, enable ? (byte)1 : (byte)0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(4), (uint)hz);
        BinaryPrimitives.WriteUInt16LittleEndian(command.AsSpan(8), (ushort)dutyPermille);
        var r = Read(command, enable ? 8 : 2);
        return enable ? U32(r, 4) : 0;
    }

    public LyLinkPwmSignal MeasurePinPwm(int pin)
    {
        LyLinkPinSession.ValidatePin(pin);
        var r = Read([0x80, 0x4c, (byte)pin, 80, 0], 4);
        if (r[2] == 0) return new(false, r[3] != 0, 0, 0, 0, 0);
        if (r.Length < 18 || U16(r, 8) > 1000)
            throw new InvalidDataException("PWM 测量回复不完整或占空比异常。");
        return new(true, false, U32(r, 4) / 10.0, U16(r, 8), U32(r, 10), U32(r, 14));
    }
}

/// <summary>Single-owner pin state. A missing write acknowledgement keeps the pin reserved until recovery.</summary>
public sealed class LyLinkPinSession(LyLinkClient? client = null)
{
    readonly LyLinkGpioMode?[] modes = new LyLinkGpioMode?[4];
    readonly LyLinkPwmOutput?[] outputs = new LyLinkPwmOutput?[4];
    int pwmMask;
    public bool Simulated => client == null;
    public bool Claimed { get; private set; }
    public bool Uncertain { get; private set; }
    public byte? Levels { get; private set; }
    public LyLinkGpioMode? Mode(int pin) => modes[pin];
    public LyLinkPwmOutput? Output(int pin) => outputs[pin];

    internal static void ValidatePin(int pin)
    {
        if (pin is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(pin));
    }

    internal static void ValidateOutput(int pin, int hz, int dutyPermille)
    {
        ValidatePin(pin);
        if (hz is < 10 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(hz));
        if (dutyPermille is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(dutyPermille));
    }

    public static int ServoDuty(int pulseMicroseconds)
    {
        if (pulseMicroseconds is < 1000 or > 2000) throw new ArgumentOutOfRangeException(nameof(pulseMicroseconds));
        return (pulseMicroseconds + 10) / 20;
    }

    void CheckAvailable()
    {
        if (Uncertain) throw new InvalidOperationException("上次操作未确认，请先恢复引脚。");
    }

    void Change(Action op, int pwmBit = 0)
    {
        CheckAvailable();
        bool previous = Claimed;
        int mask = pwmMask;
        Claimed = true;
        pwmMask |= pwmBit;
        try { op(); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            // The device explicitly rejected this command, e.g. SWD is busy.
            Claimed = previous;
            pwmMask = mask;
            throw;
        }
        catch
        {
            Levels = null;
            Uncertain = true;
            throw;
        }
    }

    public void ReadLevels()
    {
        CheckAvailable();
        Levels = null;
        Levels = client?.ReadGpioPins() ?? SimulatedLevels();
    }

    byte SimulatedLevels()
    {
        int bits = 0;
        for (int i = 0; i < 4; i++)
        {
            bool high = modes[i] switch
            {
                LyLinkGpioMode.PullUp or LyLinkGpioMode.PushPullHigh or LyLinkGpioMode.OpenDrainHigh => true,
                LyLinkGpioMode.Floating or null => i % 2 == 0,
                _ => false
            };
            if (high) bits |= 1 << i;
        }
        return (byte)bits;
    }

    public void Configure(int pin, LyLinkGpioMode mode)
    {
        ValidatePin(pin);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Change(() =>
        {
            byte? levels = client?.SetGpioMode(pin, mode);
            modes[pin] = mode;
            Levels = levels ?? SimulatedLevels();
        });
    }

    public void Pulse(int pin, bool high, int ms)
    {
        ValidatePin(pin);
        if (ms is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(ms));
        Change(() => Levels = client?.PulseGpio(pin, high, ms) ?? SimulatedLevels());
    }

    public void StartPwm(int pin, int hz, int dutyPermille)
    {
        ValidateOutput(pin, hz, dutyPermille);
        Change(() =>
        {
            uint actual = client?.SetPinPwm(pin, true, hz, dutyPermille) ?? (uint)hz;
            outputs[pin] = new(hz, dutyPermille, actual);
        }, 1 << pin);
    }

    public void StopPwm(int pin)
    {
        ValidatePin(pin);
        CheckAvailable();
        if (outputs[pin] == null) return;
        Change(() => Disable(pin));
        if (pwmMask == 0) Restore();
    }

    void Disable(int pin)
    {
        var output = outputs[pin];
        client?.SetPinPwm(pin, false, output?.RequestedHz ?? 1000, output?.DutyPermille ?? 500);
        outputs[pin] = null;
        pwmMask &= ~(1 << pin);
    }

    public LyLinkPwmSignal Measure(int pin)
    {
        ValidatePin(pin);
        CheckAvailable();
        if (pwmMask != 0) throw new InvalidOperationException("请先停止全部输出再测量。");
        if (client == null) return pin switch
        {
            0 => new(true, false, 1000, 350, 350, 1000),
            1 => new(true, false, 50, 75, 1500, 20000),
            _ => new(false, pin == 2, 0, 0, 0, 0)
        };
        LyLinkPwmSignal? signal = null;
        Change(() => signal = client.MeasurePinPwm(pin));
        Restore();
        return signal!;
    }

    public void Restore()
    {
        if (!Claimed) return;
        List<Exception> failures = [];
        for (int i = 0; i < 4; i++)
        {
            if ((pwmMask & (1 << i)) == 0) continue;
            try { Disable(i); }
            catch (Exception ex) { failures.Add(ex); }
        }
        try { client?.RestoreGpio(); }
        catch (Exception ex) { failures.Add(ex); }
        Levels = null;
        if (failures.Count != 0)
        {
            Uncertain = true;
            throw new IOException($"恢复引脚未获确认，请核对输出并重试。{failures[0].Message}", new AggregateException(failures));
        }
        Array.Clear(modes);
        Claimed = Uncertain = false;
    }
}
