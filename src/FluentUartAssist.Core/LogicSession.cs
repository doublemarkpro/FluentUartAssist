using System.Diagnostics;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

public sealed record SamplingView(long Received, int Acquired, int Saved, bool Waiting, LiveStrip Preview, int Edges = 0);

public sealed class LogicSession(LogicSampling settings, string directory, bool rolling = false)
{
    public string? LastFile { get; private set; }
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
    private int _immediate;
    // Zero is the auto-fit state. A manual zoom always starts from the visible history.
    private int _scale = rolling ? 0 : LiveStrip.DefaultScale(settings.Rate);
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

    public async Task RunAsync(Action<LogicSampler, Action<LogicWindow>, Action<LogicSampler>, CancellationToken> source,
        Action<SamplingView> preview, CancellationToken stop)
    {
        settings.Validate();
        var history = new LogicHistory(settings.Pins.Length, EdgeBudget);
        var sampler = new LogicSampler(settings, rolling) { History = history };
        if (settings.Repeat == 0 && settings.Triggered) throw new ArgumentException("连续记录不能设置条件触发。");
        Directory.CreateDirectory(directory);
        string prefix = Path.Combine(directory, $"Logic-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}");
        string journal = prefix + ".txt";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        int windowBytes = ((settings.Depth + 63) / 64) * 8 * settings.Pins.Length;
        int capacity = Math.Clamp(64 * 1024 * 1024 / windowBytes, 1, 32);
        var queue = Channel.CreateBounded<LogicWindow>(new BoundedChannelOptions(capacity) { SingleReader = true });
        string status = "已完成";
        int wholeFileCount = 0;
        var timer = Stopwatch.StartNew();
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in queue.Reader.ReadAllAsync())
                {
                    string path = $"{prefix}-{Saved + 1:D5}.dsl";
                    frame.Save(path);
                    LastFile = path;
                    wholeFileCount = frame.First == 0 ? frame.Count : 0;
                    LastTrigger = frame.Trigger;
                    Interlocked.Increment(ref _saved);
                    File.AppendAllText(journal, $"{Path.GetFileName(path)}\t{frame.First}\t{frame.Count}\t{frame.Trigger?.ToString() ?? "-"}\n");
                }
            }
            catch (Exception ex) { queue.Writer.TryComplete(ex); cancel.Cancel(); throw; }
        });
        try
        {
            File.WriteAllText(journal, $"采样率 {settings.Rate} Hz · 通道 {string.Join(",", settings.Pins.Select(p => p.Id))}\n文件\t首样点\t样点数\t段内触发点\n");
            await Task.Run(async () =>
            {
                void Offer(LogicWindow frame)
                {
                    if (!queue.Writer.TryWrite(frame)) throw new IOException("记录队列已满，无法继续无损保存，已停止采集。");
                }
                void Tick(LogicSampler current)
                {
                    if (Interlocked.Exchange(ref _immediate, 0) != 0) current.TriggerNow();
                    if (timer.ElapsedMilliseconds < 65 && !current.Done) return;
                    timer.Restart();
                    Volatile.Write(ref _previewCount, current.Received);
                    int scale = Volatile.Read(ref _scale);
                    preview(new(current.Received, current.Completed, Saved, current.Waiting, current.Live(scale, scale == 0), history.Edges));
                }
                bool stopped;
                try
                {
                    source(sampler, Offer, Tick, cancel.Token);
                    if (!sampler.Done && !cancel.IsCancellationRequested)
                        throw new IOException("数据流意外中断，可能丢样。");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                finally
                {
                    LimitReached = sampler.LimitReached;
                    stopped = LimitReached || !sampler.Done;
                    if (history.Overflow)
                    {
                        _paused = sampler;
                        Volatile.Write(ref _previewCount, sampler.Received);
                        HistoryOverflow = stopped;
                    }
                    else if (stopped) StoppedCapture = sampler.Freeze();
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
                        File.AppendAllText(journal, $"全程波形\t{Path.GetFileName(path)}\t{capture.Count}\n");
                    }
                }
            }
            catch (Exception e) { status = "记录失败 · " + e.Message; throw; }
            finally
            {
                if (File.Exists(journal))
                    File.AppendAllText(journal, $"{status} · 已接收 {sampler.Received} · 已保存 {Saved} 段" +
                        (sampler.PartialPacket ? " · 末尾不足 64 样点的通道组未保存" : "") + "\n");
            }
        }
    }
}
