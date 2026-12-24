using System.Diagnostics;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

public sealed record SamplingView(long Received, int Acquired, int Saved, bool Waiting, LiveStrip Preview, int Edges = 0)
{
    public long ElapsedSeconds => Received / Preview.Rate;
    public string Elapsed => Clock(ElapsedSeconds);

    // Keep total hours across midnight. A partial last second is still time remaining.
    private static string Clock(long seconds) => $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";

    public string Remaining(long target)
    {
        if (target == 0) return "不限时";
        long left = Math.Max(0, target - Received);
        return Clock(left / Preview.Rate + (left % Preview.Rate == 0 ? 0 : 1));
    }

    // Truncate the last tenth so 100% is reserved for the actual target.
    public static double Percent(long count, long limit) => limit <= 0 ? 0 :
        Math.Floor(1000d * Math.Clamp(count, 0, limit) / limit) / 10;
}

public sealed class LogicSession(LogicSampling settings, string directory, bool rolling = false)
{
    public string? LastFile { get; private set; }
    public string? SeriesFile { get; private set; }
    public string? Journal { get; private set; }
    public RecordingPlan? Plan => settings.Recording;
    public long FreeBytes => Interlocked.Read(ref _freeBytes);
    private long _freeBytes;
    internal Func<string, RecordingDisk> Disk { get; init; } = RecordingDisk.Read;
    public LogicCapture? StoppedCapture { get; private set; }
    public string? StoppedFile { get; private set; }
    public bool LimitReached { get; private set; }
    public bool HistoryOverflow { get; private set; }
    private LogicSampler? _paused;
    public LiveStrip? PausedPreview() => _paused?.Live(Scale, FullHistory);
    internal int EdgeBudget { get; init; } = LogicCapture.EdgeLimit;
    public int? LastTrigger { get; private set; }
    public int Saved => Volatile.Read(ref _saved);
    private int _saved;
    private long _segmentBytes;
    public long SegmentBytes => Interlocked.Read(ref _segmentBytes);
    private int _immediate;
    // Zero is the auto-fit state. A manual zoom always starts from the visible history.
    private int _scale = rolling || settings.RecordingSamples.HasValue ? 0 : LiveStrip.DefaultScale(settings.Rate);
    private long _previewCount;
    public bool FullHistory => Volatile.Read(ref _scale) == 0;
    public void ShowAll() => Volatile.Write(ref _scale, 0);
    public int Depth => settings.Depth;
    public int Scale
    {
        get
        {
            int scale = Volatile.Read(ref _scale);
            return scale != 0 ? scale : LiveStrip.Cover(Volatile.Read(ref _previewCount));
        }
        set => Volatile.Write(ref _scale, LiveStrip.ClampScale(value));
    }
    public void ResetZoom() => Scale = LiveStrip.DefaultScale(settings.Rate);

    public void TriggerNow() => Interlocked.Exchange(ref _immediate, 1);

    private static long StreamMemoryBudget()
    {
        var memory = GC.GetGCMemoryInfo();
        long headroom = memory.HighMemoryLoadThresholdBytes - memory.MemoryLoadBytes;
        return Math.Min(memory.TotalAvailableMemoryBytes / 16, headroom / 4);
    }

    public async Task RunAsync(Action<LogicSampler, Action<LogicWindow>, Action<LogicSampler>, CancellationToken> source,
        Action<SamplingView> preview, CancellationToken stop)
    {
        settings.Validate();
        var history = Plan == null ? new LogicHistory(settings.Pins.Length, EdgeBudget) : null;
        var sampler = new LogicSampler(settings, rolling) { History = history };
        if (settings.Repeat == 0 && settings.Triggered) throw new ArgumentException("连续记录不能设置条件触发。");
        Directory.CreateDirectory(directory);
        string name = $"Logic-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}";
        string output = directory;
        if (Plan is { } plan)
        {
            _freeBytes = Disk(directory).Free;
            plan.CheckSpace(_freeBytes, true);
            output = Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
        }
        string prefix = Path.Combine(output, name);
        string journal = Journal = prefix + ".txt";
        using var index = Plan == null ? null : LogicSeries.Create(SeriesFile = prefix + LogicSeries.Extension, settings);
        using var log = new StreamWriter(new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        int windowBytes = ((settings.Depth + 63) / 64) * 8 * settings.Pins.Length;
        int capacity = Plan?.QueueCapacity(StreamMemoryBudget()) ?? Math.Clamp((64 << 20) / windowBytes, 1, 32);
        var queue = Channel.CreateBounded<LogicWindow>(new BoundedChannelOptions(capacity) { SingleReader = true });
        int peakQueued = 0, slowestSegment = 0;
        TimeSpan slowest = TimeSpan.Zero;
        string status = "已完成";
        int wholeFileCount = 0;
        var timer = Stopwatch.StartNew();
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in queue.Reader.ReadAllAsync())
                {
                    long start = Stopwatch.GetTimestamp();
                    string path = $"{prefix}-{Saved + 1:D5}.dsl";
                    if (index != null)
                    {
                        if (Saved >= RecordingPlan.MaxSegments) throw new IOException("已达到长时记录分段上限。");
                        long free = Disk(output).Free;
                        Interlocked.Exchange(ref _freeBytes, free);
                        Plan!.Value.CheckSpace(free, false, frame.Count);
                        long bytes = LogicSeries.Append(index, path, frame, settings.Depth);
                        Interlocked.Add(ref _segmentBytes, bytes);
                    }
                    else frame.Save(path);
                    LastFile = path;
                    wholeFileCount = frame.First == 0 ? frame.Count : 0;
                    LastTrigger = frame.Trigger;
                    Interlocked.Increment(ref _saved);
                    log.WriteLine($"{Path.GetFileName(path)}\t{frame.First}\t{frame.Count}\t{frame.Trigger?.ToString() ?? "-"}");
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    if (elapsed > slowest) (slowest, slowestSegment) = (elapsed, Saved);
                }
            }
            catch (Exception ex) { queue.Writer.TryComplete(ex); cancel.Cancel(); throw; }
        });
        try
        {
            log.WriteLine($"采样率 {settings.Rate} Hz · 通道 {string.Join(",", settings.Pins.Select(p => p.Id))}\n文件\t首样点\t样点数\t段内触发点");
            await Task.Run(async () =>
            {
                LogicWindow? pending = null;
                void Offer(LogicWindow frame)
                {
                    if (queue.Writer.TryWrite(frame))
                    {
                        peakQueued = Math.Max(peakQueued, queue.Reader.Count);
                        return;
                    }
                    if (index == null) throw new IOException("记录队列已满，无法继续无损保存，已停止采集。");
                    // The sampler has already advanced past this complete segment.
                    // Release USB before waiting for disk, then append it in order.
                    pending = frame;
                    if (sampler.Done) return;
                    throw new IOException($"写入跟不上采集，记录队列已满（{capacity} 段）。已停止采集，请换用写入更稳定的磁盘，或降低采样率、减少通道。");
                }
                void Tick(LogicSampler current)
                {
                    if (Interlocked.Exchange(ref _immediate, 0) != 0) current.TriggerNow();
                    if (timer.ElapsedMilliseconds < 65 && !current.Done) return;
                    timer.Restart();
                    Volatile.Write(ref _previewCount, current.Received);
                    int scale = Volatile.Read(ref _scale);
                    preview(new(current.Received, current.Completed, Saved, current.Waiting, current.Live(scale, scale == 0), history?.Edges ?? 0));
                }
                bool stopped;
                try
                {
                    source(sampler, Offer, Tick, cancel.Token);
                    if (!sampler.Done && !cancel.IsCancellationRequested)
                        throw new IOException("数据流意外中断，可能丢样。");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                catch when (index != null && !cancel.IsCancellationRequested)
                {
                    // Keep a contiguous partial tail after USB disconnect, never bridge a missing frame.
                    pending ??= sampler.Tail(settings.Depth, true);
                    throw;
                }
                finally
                {
                    LimitReached = sampler.LimitReached;
                    stopped = LimitReached || !sampler.Done;
                    if (history is { Overflow: true })
                    {
                        _paused = sampler;
                        Volatile.Write(ref _previewCount, sampler.Received);
                        HistoryOverflow = stopped;
                    }
                    else if (stopped) StoppedCapture = sampler.Freeze();
                    if (pending != null) await queue.Writer.WriteAsync(pending);
                }
                if (stopped && (stop.IsCancellationRequested || LimitReached))
                {
                    status = LimitReached ? "达到全程跳变上限" : "手动停止";
                    if (sampler.Tail(settings.Depth, !rolling) is { } last)
                        await queue.Writer.WriteAsync(last);
                }
            });
        }
        catch (Exception e)
        {
            status = "未完成 · " + e.Message;
            throw;
        }
        finally
        {
            queue.Writer.TryComplete();
            try
            {
                await writer;
                if (StoppedCapture is { } capture)
                {
                    if (wholeFileCount == capture.Count) StoppedFile = LastFile;
                    else
                    {
                        string path = prefix + LogicSnapshot.Extension;
                        LogicSnapshot.Save(path, capture);
                        StoppedFile = path;
                        log.WriteLine($"全程波形\t{Path.GetFileName(path)}\t{capture.Count}");
                    }
                }
            }
            catch (Exception e) { status = "记录失败 · " + e.Message; throw; }
            finally
            {
                if (index != null && slowestSegment > 0)
                    log.WriteLine($"写入队列峰值 {peakQueued}/{capacity} 段 · 最慢第 {slowestSegment} 段 · 保存耗时 {slowest.TotalMilliseconds:F1} ms");
                log.WriteLine($"{status} · 已接收 {sampler.Received} · 已保存 {Saved} 段" +
                    (sampler.PartialPacket ? " · 末尾不足 64 样点的通道组未保存" : ""));
            }
        }
    }
}
