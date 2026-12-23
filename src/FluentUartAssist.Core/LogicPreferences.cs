namespace FluentUartAssist.Core;

public sealed record SamplingSettings(int Channels, TimingSettings Timing, LogicPin[] Pins,
    double CustomLength, int CustomUnit, double Voltage, bool Repeat, int Repeats, int Position, bool Any)
{
    public SampleProfile? ValidProfile()
    {
        var profile = SampleProfile.Options.FirstOrDefault(p => p.Channels == Channels);
        if (profile == null || Pins == null || Pins.Length > Channels ||
            Pins.Any(p => p == null || p.Id is < 0 or > 15 || !Enum.IsDefined(p.Condition)) ||
            Pins.DistinctBy(p => p.Id).Count() != Pins.Length ||
            CustomLength is not (>= 1 and <= 31536000) || CustomUnit is < 0 or > 2 ||
            Voltage is not (>= 0.1 and <= 3.3) || Repeats is < 2 or > 10000 || Position is < 0 or > 99)
            return null;
        return profile;
    }
}

// Like a bench project, remember a reference to the rule, never its private contents.
public sealed record DecoderSettings(LogicBus[] Buses, int Tx, int Rx, int TimeoutMs, double GapChars,
    bool SplitLines, bool Mixed, bool SessionRule, string? ProtocolFile, PayloadField? Field)
{
    public static DecoderSettings From(LogicReport report, string? protocolFile)
    {
        var plan = report.Plan;
        return new(plan.Buses, plan.Tx, plan.Rx, plan.TimeoutMs, plan.GapChars, plan.SplitLines, plan.Mixed,
            plan.Protocol != null && protocolFile == null, plan.Protocol != null ? protocolFile : null, report.Field);
    }

    public LogicBus[] Compatible(LogicCapture capture)
    {
        if (Buses is not { Length: <= 64 } || TimeoutMs <= 0 || GapChars is not (>= 0.1 and <= 10000)) return [];
        var pins = capture.Channels.Select(c => c.Id).ToHashSet();
        return Buses.Where(b => b != null && Enum.IsDefined(b.Kind) && Enum.IsDefined(b.Format) &&
            Enum.IsDefined(b.TextEncoding) && b.A >= 0 && b.Pins.All(pins.Contains) &&
            b.Pins.Distinct().Count() == b.Pins.Length && (b.Kind switch
            {
                LogicKind.Spi => (b.B >= 0 || b.C >= 0) && b.Mode is >= 0 and <= 3,
                LogicKind.I2c => b.B >= 0,
                _ => LogicSerialRate.CanDecode(capture.Rate, b.Baud) && b.Bits is 7 or 8 &&
                     b.Parity is >= 0 and <= 2 && b.Stops is 1 or 2
            })).ToArray();
    }

    public LogicReport Prepare(LogicCapture capture, LogicBus[] buses, FrameSpec? protocol)
    {
        bool Serial(int pin) => buses.Any(b => b.A == pin && b.Kind is LogicKind.Uart or LogicKind.Modbus);
        bool pair = Tx != Rx && Serial(Tx) && Serial(Rx);
        bool mixed = Mixed && buses.Any(b => b.Kind == LogicKind.Uart);
        if (!buses.Any(b => b.UseProtocol && b.Kind != LogicKind.Modbus && (!mixed || b.Kind == LogicKind.Uart)))
            protocol = null;
        var plan = new LogicPlan(buses, protocol, pair ? Tx : -1, pair ? Rx : -1, TimeoutMs, GapChars,
            SplitLines, mixed && protocol != null);
        Field?.Validate(FrameSpec.MaxSize);
        return new(capture, plan, [], protocol == null ? Field : null) { Pending = true };
    }
}
