namespace FluentUartAssist.Core;

public enum AcquisitionMode { Buffer, Stream }

public sealed class AcquisitionTiming
{
    public AcquisitionMode Mode { get; private set; }
    public bool Streaming => Mode == AcquisitionMode.Stream;
    public SampleTiming Buffer { get; private set; } = new(1_000_000, 1 << 20);
    public int StreamSeconds { get; private set; } = 60;
    private long? _streamRate;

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
        if (Streaming) _streamRate = rate;
        else Buffer = Buffer.ChangeRate(rate, false);
    }

    public void SelectDepth(int depth) => Buffer = new(Buffer.Rate, depth);

    // Only the mode selector can switch modes, even when both lists contain "1 min".
    public (int Value, string Label)[] Choices() => Streaming
        ? RecordingPlan.Choices(Rate)
        : Buffer.Durations(false).Select(depth => (depth, Buffer.DurationLabel(depth))).ToArray();

    public int Duration
    {
        get => Streaming ? StreamSeconds : Buffer.Depth;
        set
        {
            if (Streaming) StreamSeconds = value;
            else Buffer = new(Buffer.Rate, value, KeepDuration: true);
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
