using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.VisualBasic.FileIO;

namespace FluentUartAssist.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SignalShape>))]
public enum SignalShape { Hold, Fixed, Random, Walk, Sine, Square, Triangle, Up, Down, Counter, Formula, Replay, Spike }

public sealed record SlaveSignal(int Area, int Address, SignalShape Shape, int Min, int Max, int Period, int Step,
    int Source, string Expression, ushort[] Samples)
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SlaveSignal, Func<double,double>> Compiled = new();
    internal double Compute(double value) => Compiled.GetValue(this, s => Formula.Compile(s.Expression))(value);
    public void Validate(SlaveStation station)
    {
        if (Area is < 0 or > 3 || !station.Areas[Area].Contains(Address, 1) || !Enum.IsDefined(Shape))
            throw new ArgumentException($"动态地址 {Address} 超出数据区，请先移除相应规则。");
        int limit = Area < 2 ? 1 : 65535;
        if (Min < 0 || Max < Min || Max > limit || Period is < 50 or > 3600000 || Step is < 1 or > 65535)
            throw new ArgumentException($"取值应在 0 至 {limit}，最小值不大于最大值，间隔 50 至 3600000 ms，步长 1 至 65535。");
        if (Samples == null || Samples.Length > 8192 || Samples.Any(v => v > limit) || Shape == SignalShape.Replay && Samples.Length == 0)
            throw new ArgumentException("回放需要 1 至 8192 个有效样本。");
        if (Shape == SignalShape.Formula)
        {
            if (!station.Areas[Area].Contains(Source, 1)) throw new ArgumentException("源地址超出当前数据区。");
            _ = Formula.Compile(Expression);
        }
    }

    public static ushort[] ReadSamples(string text)
    {
        using var parser = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF')));
        parser.SetDelimiters(",", "\t", ";");
        List<ushort> data = [];
        bool first = true;
        while (!parser.EndOfData)
        {
            var row = parser.ReadFields();
            if (row == null) continue;
            if (ushort.TryParse(row[^1], out var value)) data.Add(value);
            else if (!first || !row[^1].Any(char.IsLetter)) throw new ArgumentException("CSV 最后一列须为 0 至 65535 的整数。");
            first = false;
            if (data.Count > 8192) throw new ArgumentException("样本超过 8192 个。");
        }
        return data.Count == 0 ? throw new ArgumentException("没有有效样本。") : data.ToArray();
    }
}

public sealed partial class SlaveStations
{
    private readonly long[] _requests = new long[248];
    private readonly Dictionary<(int Unit,int Area,int Address), long> _ticks = [];
    private readonly long[] _origin = new long[248];
    private long _now;
    private SlaveProfile? _startup;
    public long Changes { get; private set; }

    public void SetSignal(int unit, SlaveSignal signal)
    {
        lock (_gate)
        {
            var station = _stations[unit];
            var next = station.Signals.Where(s => s.Area != signal.Area || s.Address != signal.Address).ToList();
            if (signal.Shape != SignalShape.Hold) next.Add(signal with { Samples = [..signal.Samples] });
            var changed = station with { Signals = next.ToArray() };
            changed.Validate();
            _stations[unit] = changed;
            _ticks.Remove((unit, signal.Area, signal.Address));
        }
    }

    public void Restart(int unit)
    {
        lock (_gate)
        {
            if (_startup == null) return;
            _stations[unit] = _stations[unit] with { Areas = _startup.Stations.First(s => s.Unit == unit).Copy().Areas };
            _origin[unit] = _now;
            _requests[unit] = 0;
            foreach (var key in _ticks.Keys.Where(k => k.Unit == unit).ToArray()) _ticks.Remove(key);
            Changes++;
        }
    }

    internal async Task RunSignals(CancellationToken token)
    {
        lock (_gate)
        {
            _startup = Snapshot();
            _ticks.Clear();
            Array.Clear(_requests);
            Array.Clear(_origin);
            _now = 0;
        }
        var clock = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        try
        {
            Advance(0);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) Advance(clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { lock (_gate) _startup = null; }
    }

    internal void Advance(long milliseconds)
    {
        lock (_gate)
        {
            _now = milliseconds;
            foreach (var station in _stations.Values)
            {
                if (!station.Online) continue;
                foreach (var s in station.Signals)
                {
                    long time = milliseconds - _origin[station.Unit];
                    long n = time / s.Period;
                    double phase = time % s.Period / (double)s.Period;
                    int span = s.Max - s.Min;
                    var block = station.Areas[s.Area];
                    int old = block.Get(s.Address);
                    var key = (station.Unit, s.Area, s.Address);
                    if (s.Shape is SignalShape.Random or SignalShape.Walk or SignalShape.Formula)
                    {
                        if (_ticks.GetValueOrDefault(key, -1) == n) continue;
                        _ticks[key] = n;
                    }
                    try
                    {
                        double value = s.Shape switch
                        {
                            SignalShape.Fixed => s.Min,
                            SignalShape.Random => Random.Shared.Next(s.Min, s.Max + 1),
                            SignalShape.Walk => old + Random.Shared.Next(-s.Step, s.Step + 1),
                            SignalShape.Sine => s.Min + span * (1 + Math.Sin(Math.Tau * phase)) / 2,
                            SignalShape.Square => phase < .5 ? s.Min : s.Max,
                            SignalShape.Triangle => s.Min + span * (1 - Math.Abs(phase * 2 - 1)),
                            SignalShape.Up => s.Min + n * s.Step,
                            SignalShape.Down => s.Max - n * s.Step,
                            SignalShape.Counter => s.Min + (n * s.Step % (span + 1)),
                            SignalShape.Formula => s.Compute(block.Get(s.Source)),
                            SignalShape.Replay => s.Samples[n % s.Samples.Length],
                            SignalShape.Spike => phase < .1 ? s.Max : s.Min,
                            _ => old
                        };
                        if (!double.IsFinite(value)) continue;
                        ushort result = (ushort)Math.Clamp(Math.Round(value), s.Min, s.Max);
                        if (result == old) continue;
                        block.Set(s.Address, result);
                        Changes++;
                    }
                    catch (ArithmeticException) { /* Keep the previous value if the input is outside the formula domain. */ }
                }
            }
        }
    }
}
