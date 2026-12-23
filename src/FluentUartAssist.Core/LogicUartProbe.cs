namespace FluentUartAssist.Core;

public sealed record UartCandidate(LogicBus Bus, int Symbols, int Errors, double TimingFit, double Score)
{
    public string Format => $"{Bus.Baud} · {Bus.Bits}{"NEO"[Bus.Parity]}{Bus.Stops}" +
        (Bus.Invert ? " · 反相" : "");
}

// Limit both the edge scan and the trial decodes. The original capture and bus configuration are immutable.
public static class LogicUartProbe
{
    private static readonly int[] StandardRates = [110, 300, 600, 1200, 2400, 4800, 9600, 14400, 19200,
        28800, 31250, 38400, 56000, 57600, 76800, 115200, 128000, 153600, 230400, 250000, 256000,
        460800, 500000, 576000, 921600, 1000000, 1152000, 1500000, 1843200, 2000000, 2500000,
        3000000, 4000000, 5000000, 6000000, 8000000, 10000000, 12000000];

    public static UartCandidate[] Suggest(LogicCapture capture, int pin, bool reverse = false,
        bool rejectGlitches = true, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var source = capture.Channel(pin);
        int count = Math.Min(2048, source.Edges.Length);
        if (count < 12) return [];
        var ch = source with { Edges = source.Edges[..count] };
        long limit = count == source.Edges.Length ? capture.Count : source.Edges[count];
        var sample = new LogicCapture(capture.Rate, limit, [ch], []);
        long[] spans = new long[count - 1];
        for (int i = 1; i < count; i++) spans[i - 1] = ch.Edges[i] - ch.Edges[i - 1];
        Array.Sort(spans);
        // Reject clocks and fixed PWM. A repeating 0x55 pattern alone cannot distinguish these.
        if (spans[^1] - spans[0] <= 1 ||
            Enumerable.Range(2, count - 2).All(i => Math.Abs((ch.Edges[i] - ch.Edges[i - 2]) -
                (ch.Edges[2] - ch.Edges[0])) <= 1)) return [];
        var trials = new List<UartCandidate>();
        foreach (var (baud, fit) in Rates(capture.Rate, spans))
        {
            double bit = (double)capture.Rate / baud;
            foreach (bool invert in new[] { false, true })
            for (int bits = 7; bits <= 8; bits++)
            for (int parity = 0; parity <= 2; parity++)
            for (int stops = 1; stops <= 2; stops++)
            {
                token.ThrowIfCancellationRequested();
                var bus = new LogicBus(LogicKind.Uart, pin, Baud: baud, Invert: invert, Reverse: reverse,
                    Bits: bits, Parity: parity, Stops: stops, RejectGlitches: rejectGlitches);
                var data = LogicDecoder.Serial(sample, bus, token, 160);
                if (data.Count < 4) continue;
                int errors = data.Count(s => s.Error != null);
                if (errors * 4 > data.Count || data.All(s => s.Value == data[0].Value)) continue;
                int aligned = 0;
                int length = 1 + bits + (parity == 0 ? 0 : 1) + stops;
                for (int i = 1; i < data.Count; i++)
                    if (Math.Abs((data[i].Start - data[i - 1].Start) / bit - length) <= .32) aligned++;
                double contiguous = aligned / (data.Count - 1d);
                // Prefer frames accounting for most transitions, not a coincidental match on a few bytes.
                int covered = 0;
                foreach (var s in data)
                    covered += ch.After(s.End - 1) - ch.After(s.Start - 1);
                double coverage = Math.Min(1, (double)covered / ch.After(data[^1].End - 1));
                double score = 44 * (1 - (double)errors / data.Count) + 25 * fit + 16 * contiguous +
                    12 * coverage + 3 * Math.Min(1, data.Count / 16d);
                // An extra parity bit may also be valid payload. Keep the alternative in the list.
                if (parity != 0 && errors == 0 && data.Count >= 8) score += 1.3;
                if (bits == 8) score += .5;
                if (stops == 1) score += .25;
                if (ch.Initial != invert) score += .5;
                trials.Add(new(bus, data.Count, errors, fit, score));
            }
        }
        return trials.Where(c => c.Score >= 73).OrderByDescending(c => c.Score).Take(3).ToArray();
    }

    private static IEnumerable<(int Baud, double Fit)> Rates(long rate, long[] spans)
    {
        var speeds = new HashSet<int>(StandardRates.Where(b => LogicSerialRate.CanDecode(rate, b)));
        // A non-standard bit time can be estimated by fitting short spans to integer bit multiples.
        foreach (int quantile in new[] { 0, 5, 15, 25 })
        {
            double bit = spans[spans.Length * quantile / 100];
            if (bit < LogicSerialRate.Recommended) continue;
            for (int pass = 0; pass < 3; pass++)
            {
                double sum = 0, weight = 0;
                foreach (long span in spans)
                {
                    double n = Math.Round(span / bit);
                    if (n is < 1 or > 11 || Math.Abs(span - n * bit) > Math.Max(1.1, bit * .24)) continue;
                    sum += n * span;
                    weight += n * n;
                }
                if (weight > 0) bit = sum / weight;
            }
            double inferred = rate / bit;
            if (inferred >= 1 && inferred <= Math.Min(int.MaxValue, rate / LogicSerialRate.Recommended) &&
                !speeds.Any(b => Math.Abs(b / inferred - 1) < .016)) speeds.Add((int)Math.Round(inferred));
        }
        var rates = new List<(int Baud, double Fit)>();
        foreach (int speed in speeds)
        {
            double bit = (double)rate / speed;
            int matched = 0, singles = 0;
            double residual = 0;
            foreach (long span in spans)
            {
                double n = Math.Round(span / bit);
                if (n is < 1 or > 12) continue;
                double delta = Math.Abs(span - n * bit);
                if (delta > Math.Max(1.05, bit * .15)) continue;
                matched++;
                residual += delta / bit;
                if (n == 1) singles++;
            }
            if (singles < 2 || matched < .68 * spans.Length) continue;
            rates.Add((speed, (matched - residual) / spans.Length));
        }
        return rates.OrderByDescending(r => r.Fit).Take(4);
    }
}
