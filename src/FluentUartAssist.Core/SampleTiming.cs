namespace FluentUartAssist.Core;

// A duration chosen by the user follows the rate. A depth chosen in samples stays fixed.
public readonly record struct SampleTiming(long Rate, int Depth, bool KeepDuration = false)
{
    public const int MaxDepth = 32 * 1024 * 1024;
    public static int Minimum(bool continuous) => continuous ? 1024 * 1024 : 1024;

    public SampleTiming ChangeRate(long rate, bool continuous)
    {
        long wanted = KeepDuration ? (Depth * rate + Rate / 2) / Rate : Depth;
        return new(rate, (int)Math.Clamp(wanted, Minimum(continuous), MaxDepth), KeepDuration);
    }

    // The stream arrives in 64-sample words. Segment boundaries need not fall on word boundaries.
    public int[] Durations(bool continuous)
    {
        int minimum = Minimum(continuous);
        var sizes = new SortedSet<int> { Depth };
        ReadOnlySpan<int> microseconds = [
            20, 50, 100, 200, 500, 1_000, 2_000, 5_000, 10_000, 20_000, 50_000,
            100_000, 200_000, 500_000, 1_000_000, 2_000_000, 5_000_000, 10_000_000, 20_000_000,
            30_000_000, 60_000_000, 120_000_000, 300_000_000, 600_000_000
        ];
        foreach (int us in microseconds)
        {
            long samples = Rate * us / 1_000_000;
            if (samples >= minimum && samples <= MaxDepth) sizes.Add((int)samples);
        }
        return sizes.Reverse().ToArray();
    }

    public string DurationLabel(int depth)
    {
        decimal seconds = (decimal)depth / Rate;
        if (seconds >= 60 && seconds % 60 == 0) return $"{seconds / 60:0} min";
        if (seconds >= 1) return $"{seconds:0.########} s";
        if (seconds >= .001m) return $"{seconds * 1000:0.#####} ms";
        return $"{seconds * 1000000:0.##} µs";
    }

    public static string DepthLabel(int samples) =>
        samples % 1048576 == 0 ? $"{samples / 1048576} MiSa" :
        samples % 1000000 == 0 ? $"{samples / 1000000} MSa" :
        samples % 1024 == 0 ? $"{samples / 1024} KiSa" : $"{samples:N0} Sa";
}
