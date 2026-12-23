namespace FluentUartAssist.Core;

public enum AcquisitionMode { Buffer, Stream }

public sealed record TimingSettings(AcquisitionMode Mode, SampleTiming Buffer, long? StreamRate,
    int StreamSeconds, bool FixedReference);

public sealed class AcquisitionTiming
{
    public AcquisitionMode Mode { get; private set; }
    public bool Streaming => Mode == AcquisitionMode.Stream;
    public SampleTiming Buffer { get; private set; } = new(1_000_000, 1_000_000, KeepDuration: true);
    public bool FixedReference { get; set; }
    public int StreamSeconds => FixedReference ? RecordingPlan.Reference : _streamSeconds;
    private int _streamSeconds = 60;
    private long? _streamRate;

    public TimingSettings Settings() => new(Mode, Buffer, _streamRate, _streamSeconds, FixedReference);

    public static AcquisitionTiming Restore(TimingSettings? saved, SampleProfile profile)
    {
        if (saved == null || !Enum.IsDefined(saved.Mode) ||
            !LogicSampling.Rates.Contains(saved.Buffer.Rate) || saved.Buffer.Depth is < 1024 or > SampleTiming.MaxDepth ||
            saved.StreamRate is long rate && !LogicSampling.Rates.Contains(rate) ||
            !RecordingPlan.Choices().Any(c => c.Seconds == saved.StreamSeconds)) return new();

        var timing = new AcquisitionTiming
        {
            Buffer = saved.Buffer, _streamRate = saved.StreamRate, _streamSeconds = saved.StreamSeconds,
            FixedReference = saved.FixedReference
        };
        timing.SelectMode(saved.Mode, profile);
        return timing;
    }

    public long Rate => Streaming ? _streamRate!.Value : Buffer.Rate;

    public void SelectMode(AcquisitionMode mode, SampleProfile profile)
    {
        Mode = mode;
        // Inherit the current rate on first use only. Channel limits are shared.
        if (Streaming) _streamRate ??= Buffer.Rate;
        if (Rate > profile.Maximum) ChangeRate(profile.Maximum);
    }

    public void ChangeRate(long rate)
    {
        if (Streaming) { _streamRate = rate; return; }
        Buffer = Buffer.ChangeRate(rate, false);
        // Stay on a time preset at the buffer limits. Keep explicit sample depths exact.
        if (Buffer.KeepDuration && (Buffer.Depth == SampleTiming.MaxDepth || Buffer.Depth == SampleTiming.Minimum(false)))
        {
            var presets = Buffer.Durations(false);
            Buffer = Buffer with { Depth = Buffer.Depth == SampleTiming.MaxDepth ? presets[0] : presets[^1] };
        }
    }

    public void SelectDepth(int depth) => Buffer = new(Buffer.Rate, depth);

    // Only the mode selector can switch modes, even when both lists contain "1 min".
    public (int Value, string Label)[] Choices() => Streaming
        ? RecordingPlan.Choices()
        : Buffer.Durations(false).Select(depth => (depth, Buffer.DurationLabel(depth))).ToArray();

    public int Duration
    {
        get => Streaming ? StreamSeconds : Buffer.Depth;
        set
        {
            if (!Streaming) Buffer = new(Buffer.Rate, value, KeepDuration: true);
            else
            {
                FixedReference = value == RecordingPlan.Reference;
                if (!FixedReference) _streamSeconds = value;
            }
        }
    }

    public long TargetSamples(double customSeconds)
    {
        if (StreamSeconds == RecordingPlan.Reference) return RecordingPlan.ReferenceDepth;
        if (StreamSeconds != RecordingPlan.Custom) return checked(Rate * StreamSeconds);
        if (!double.IsFinite(customSeconds) || customSeconds < 1 || customSeconds > 31536000)
            throw new ArgumentException("自定义时长应为 1 秒至 365 天。");
        return checked((long)Math.Round(customSeconds * Rate));
    }

    public LogicSampling CreateSampling(IEnumerable<LogicPin> pins, bool immediate, int repeat, int position,
        bool any, double threshold, double customSeconds)
    {
        bool bypass = Streaming || immediate;
        return new LogicSampling(Rate, Streaming ? RecordingPlan.SegmentDepth(Rate) : Buffer.Depth,
            pins.Select(p => bypass ? new LogicPin(p.Id) : p).ToArray(), bypass ? 0 : position,
            bypass ? 0 : repeat, !bypass && any, threshold)
        { RecordingSamples = Streaming ? TargetSamples(customSeconds) : null };
    }
}
