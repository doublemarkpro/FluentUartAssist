using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace FluentUartAssist.Core;

public readonly record struct LyLinkSample(double Seconds, double Volts, double Milliamps, bool Gap = false)
{
    public double Milliwatts => Volts * Math.Abs(Milliamps);
}

public sealed record LyLinkMeter(bool Present, bool Powered, bool Tripped, double Volts, double Milliamps,
    double Milliwatts, int? LimitMa, int? RateHz, double? PeakMa, double? ChargeMah);

public sealed record LyLinkBatch(uint? Cursor, uint Dropped, int RateHz, LyLinkSample[] Samples);

public enum LyLinkControl : byte { Off = 0, On = 1, Limit = 2, Restore = 3, Rate = 5, ClearCharge = 6 }

/// <summary>One caller at a time. Only explicit user actions can issue a meter control request.</summary>
public sealed partial class LyLinkClient(Func<byte[], byte[]> exchange)
{
    public string Product => Info(2);
    public string Firmware => Info(9);

    string Info(byte field)
    {
        var r = exchange([0, field]);
        if (r.Length < 2 || r[0] != 0 || r[1] > r.Length - 2)
            throw new InvalidDataException("调试器信息回复不完整。");
        return Encoding.UTF8.GetString(r, 2, r[1]).TrimEnd('\0').Trim();
    }

    byte[] Read(byte[] command, int min)
    {
        var r = exchange(command);
        if (r.Length < 2 || r[0] != 0x80) throw new InvalidDataException("LY-Link 回复标识错误。");
        if (r[1] == 0xfe) throw new InvalidOperationException("SWD 正被调试器占用，请在调试结束后重试。");
        if (r[1] != 0) throw new NotSupportedException($"调试器拒绝命令 0x{command[1]:X2}（状态 0x{r[1]:X2}）。");
        if (r.Length < min) throw new InvalidDataException("LY-Link 回复长度不足。");
        return r;
    }

    // This operation uses SWD. Never issue it in the background polling loop.
    public string IdentifyTarget() => ReadTargetInfo() is { } info ? info.Model : "未识别到目标";

    public LyLinkTargetInfo? ReadTargetInfo()
    {
        var r = Read([0x80, 0x77, (byte)'L', (byte)'Y', (byte)'J', (byte)'1'], 20);
        if (r[3] == 0) return null;
        var model = r.Length >= 52 ? Encoding.ASCII.GetString(r, 20, 32).Split('\0')[0].Trim() : "";
        return new(model.Length > 0 ? model : "Cortex-M", U32(r, 4), U32(r, 8), U32(r, 12), U32(r, 16));
    }

    static ushort U16(byte[] b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
    static uint U32(byte[] b, int i) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));
    static int I32(byte[] b, int i) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i));

    public LyLinkMeter ReadMeter()
    {
        var r = Read([0x80, 0x45], 16);
        bool extended = r.Length >= 28;
        return new(r[2] != 0, (r[3] & 1) != 0, (r[3] & 2) != 0,
            U32(r, 4) / 1e6, I32(r, 8) / 1000d, U32(r, 12) / 1000d,
            r.Length >= 18 ? U16(r, 16) : null, extended ? U16(r, 18) : null,
            extended ? U32(r, 20) / 1000d : null, extended ? U32(r, 24) / 1000d : null);
    }

    /// <summary>Null requests the current head. Samples carry device intervals in seconds until appended to a series.</summary>
    public LyLinkBatch ReadBatch(uint? cursor)
    {
        byte[] request = [0x80, 0x4f, 60, (byte)'M', (byte)'2', (byte)(cursor.HasValue ? 1 : 0), 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(6), cursor ?? 0);
        var r = Read(request, 8);
        if (r[2] == 0) throw new NotSupportedException("当前调试器没有可用的功耗传感器。");
        int n = r[4], format = r[5], rate = U16(r, 6), end = 8 + 8 * n;
        if (n > 60 || r.Length < end) throw new InvalidDataException("功耗数据批次不完整。");
        if (format > 1) throw new NotSupportedException($"不支持的功耗采样格式 {format}。");
        uint? next = null;
        uint dropped = 0;
        if (r.Length >= end + 2 && r.AsSpan(end, 2).SequenceEqual("M2"u8))
        {
            if (r.Length < end + 10) throw new InvalidDataException("功耗游标回复不完整。");
            next = U32(r, end + 2);
            dropped = U32(r, end + 6);
        }
        var samples = new LyLinkSample[n];
        for (int i = 0, offset = 8; i < n; i++, offset += 8)
        {
            int raw = U16(r, offset);
            double dt = format == 0 ? raw * 10e-6 : (raw & 0xfff) * 50e-6;
            samples[i] = new(dt, U16(r, offset + 2) / 1000d, I32(r, offset + 4) / 1000d);
        }
        return new(next, dropped, rate, samples);
    }

    // No implicit power cycles, calibration, disabling protection, or retries on lost acknowledgement.
    public LyLinkMeter Apply(LyLinkControl command, int value, LyLinkMeter expected)
    {
        bool valid = command switch
        {
            LyLinkControl.Limit => value is >= 1 and <= 800 && expected.LimitMa.HasValue,
            LyLinkControl.Rate => value is >= 20 and <= 1000 && expected.RateHz.HasValue,
            LyLinkControl.Restore => value == 0 && expected.Tripped,
            LyLinkControl.ClearCharge => value == 0 && expected.ChargeMah.HasValue,
            LyLinkControl.Off => value == 0 && expected.Powered && !expected.Tripped,
            LyLinkControl.On => value == 0 && !expected.Powered && !expected.Tripped,
            _ => false
        };
        if (!valid || !expected.Present) throw new ArgumentOutOfRangeException(nameof(value), "当前状态或参数不允许此操作。");
        var before = ReadMeter();
        if (!before.Present || before.Powered != expected.Powered || before.Tripped != expected.Tripped ||
            before.LimitMa != expected.LimitMa || before.RateHz != expected.RateHz)
            throw new InvalidOperationException("调试器状态已变化，未发送控制命令。请核对后重试。");
        long started = Stopwatch.GetTimestamp();
        var ack = Read([0x80, 0x46, (byte)command, (byte)value, (byte)(value >> 8)], 3);
        if (ack[2] == 0) throw new InvalidOperationException("调试器未确认操作，请检查设备回读值。");
        var after = ReadMeter();
        bool confirmed = after.Present && command switch
        {
            LyLinkControl.Off => !after.Powered,
            LyLinkControl.On => after.Powered && !after.Tripped,
            LyLinkControl.Restore => !after.Tripped,
            LyLinkControl.Limit => after.LimitMa == value,
            LyLinkControl.Rate => after.RateHz == value,
            // An unchanged positive counter does not confirm a reset. Allow for charge accumulated
            // during the round trip at 800 mA, rounded up to the probe's 1 µAh resolution.
            LyLinkControl.ClearCharge => before.ChargeMah.HasValue && after.ChargeMah is double charge &&
                (charge == 0 || charge < before.ChargeMah &&
                    charge <= Math.Ceiling(800 * Stopwatch.GetElapsedTime(started).TotalSeconds / 3.6) / 1000),
            _ => false
        };
        if (!confirmed) throw new InvalidOperationException("操作后读数与预期不一致，请确认调试器当前状态。");
        return after;
    }
}
