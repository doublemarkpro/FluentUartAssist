using System.Text;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

public static class Transfer
{
    public static async Task BatchAsync(IPacketSender session, IReadOnlyList<CommandSpec> commands,
        int repeat, int interval, Action<long, long> progress, CancellationToken token)
    {
        if (commands.Count == 0 || repeat is < 1 or > 10000 || interval < 0)
            throw new ArgumentException("请选择指令并填写有效的次数和间隔");
        var queue = commands.Select(c => (Packet: c.Build(), c.DelayMs, c.RepeatCount)).ToArray();
        if (queue.Any(q => q.Packet.Bytes.Length == 0 || q.DelayMs is < 0 or > 3600000 || q.RepeatCount is < 1 or > 10000))
            throw new ArgumentException("批次包含无效指令、间隔或重复次数");
        long total = repeat * queue.Sum(q => (long)q.RepeatCount), sent = 0;
        for (int i = 0; i < repeat; i++)
        {
            foreach (var item in queue)
            {
                for (int j = 0; j < item.RepeatCount; j++)
                {
                    token.ThrowIfCancellationRequested();
                    await session.SendAsync(item.Packet.Bytes, token).ConfigureAwait(false);
                    progress(++sent, total);
                    if (sent < total)
                        await Task.Delay(item.DelayMs > 0 ? item.DelayMs : interval, token).ConfigureAwait(false);
                }
            }
        }
    }

    public static async Task FileAsync(IPacketSender session, Stream input, int chunk, int interval,
        Action<long, long> progress, CancellationToken token)
    {
        if (chunk is < 1 or > 4096 || interval < 0) throw new ArgumentException("分包参数无效");
        byte[] buffer = new byte[chunk];
        long size = input.Length, sent = 0;
        if (size == 0) throw new ArgumentException("文件为空");
        while (sent < size)
        {
            int count = (int)Math.Min(chunk, size - sent);
            await input.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            await session.SendAsync(count == chunk ? buffer : buffer[..count], token).ConfigureAwait(false);
            sent += count;
            progress(sent, size);
            if (sent < size) await Task.Delay(interval, token).ConfigureAwait(false);
        }
    }
}

/// <summary>Bounded asynchronous sink. Drains accepted data on stop and reports overload.</summary>
public sealed class LogConsumer : IAsyncDisposable
{
    private readonly Channel<TrafficEntry> _queue = Channel.CreateBounded<TrafficEntry>(4096);
    private readonly TrafficLog _source;
    private readonly bool _rxOnly;
    private readonly CancellationTokenSource _cancel = new();
    private readonly bool _drain;
    private long _bytesPending;
    private int _stopped;
    public Task Completion { get; }
    public Exception? Failure { get; private set; }
    public long ReceivedBytes => Interlocked.Read(ref _received);
    private long _received;

    private LogConsumer(TrafficLog source, bool rxOnly, bool drain,
        Func<LogConsumer, CancellationToken, Task> consume)
    {
        _source = source;
        _rxOnly = rxOnly;
        _drain = drain;
        source.Appended += Offer;
        Completion = Task.Run(async () =>
        {
            try { await consume(this, _cancel.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
            catch (Exception ex) { Failure = ex; }
            finally { source.Appended -= Offer; }
        });
    }

    private void Offer(TrafficEntry entry)
    {
        if ((_rxOnly && entry.Direction != Direction.RX) || Volatile.Read(ref _stopped) != 0) return;
        if (Interlocked.Add(ref _bytesPending, entry.Bytes.Length) > 16 * 1024 * 1024 || !_queue.Writer.TryWrite(entry))
            _queue.Writer.TryComplete(new IOException($"处理队列已满，未能记录第 {entry.Id} 条及后续数据。"));
        else Interlocked.Add(ref _received, entry.Bytes.Length);
    }

    private async Task Consume(CancellationToken token,
        Func<TrafficEntry, Task> handle)
    {
        await foreach (var entry in _queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            await handle(entry).ConfigureAwait(false);
            Interlocked.Add(ref _bytesPending, -entry.Bytes.Length);
        }
    }

    public static LogConsumer ParseFrames(TrafficLog source, FrameSpec spec, Action<WireFrame> emit)
    {
        spec.Validate();
        WireParser? parser = null;
        int session = -1;
        return new(source, true, true, (reader, token) => reader.Consume(token, entry =>
        {
            if (parser == null || entry.Session != session) parser = new(spec);
            session = entry.Session;
            parser.Feed(entry.Bytes, entry.Time, emit);
            return Task.CompletedTask;
        }));
    }

    public static LogConsumer Record(TrafficLog source, Stream output, bool binary) =>
        Record(source, Task.FromResult(output), binary ? CaptureFormat.RawRx : CaptureFormat.Hex);

    // Subscribe synchronously so a slow file open cannot lose the first exchange.
    public static LogConsumer Record<TStream>(TrafficLog source, Task<TStream> opening, CaptureFormat format,
        Charset receive = Charset.Utf8, Charset send = Charset.Utf8) where TStream : Stream
    {
        bool binary = format == CaptureFormat.RawRx;
        return new(source, binary, true, async (reader, token) =>
        {
            await using (var output = await opening.ConfigureAwait(false))
            {
                var wire = format == CaptureFormat.Hex ? WireFormat.Hex : WireFormat.Text;
                var rx = new TrafficFormatter(wire, receive);
                var tx = new TrafficFormatter(wire, send);
                await reader.Consume(token, async entry =>
                {
                    var formatter = entry.Direction == Direction.RX ? rx : tx;
                    byte[] bytes = binary ? entry.Bytes : Encoding.UTF8.GetBytes(
                        $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff}\t{entry.Direction}\t{formatter.Format(entry)}\r\n");
                    await output.WriteAsync(bytes, token).ConfigureAwait(false);
                    // Make short exchanges visible to other readers without flushing each item in a burst.
                    if (!reader._queue.Reader.TryPeek(out _))
                        await output.FlushAsync(token).ConfigureAwait(false);
                }).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
        });
    }

    public static LogConsumer Reply(TrafficLog source, SerialSession session, IReadOnlyList<CommandSpec> commands,
        int delayMs = 0)
    {
        if (delayMs is < 0 or > 3600000) throw new ArgumentOutOfRangeException(nameof(delayMs));
        var rules = new ReplyMatcher(commands);
        return new(source, true, false, (reader, token) => reader.Consume(token, async entry =>
        {
            foreach (var bytes in rules.Feed(entry.Bytes, Environment.TickCount64))
            {
                if (delayMs > 0) await Task.Delay(delayMs, token).ConfigureAwait(false);
                await session.SendAsync(bytes, token).ConfigureAwait(false);
                Interlocked.Increment(ref reader._replyCount);
            }
        }));
    }

    private long _replyCount;
    public long ReplyCount => Interlocked.Read(ref _replyCount);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _source.Appended -= Offer;
            if (!_drain) _cancel.Cancel();
            _queue.Writer.TryComplete();
        }
        await Completion.ConfigureAwait(false);
        _cancel.Dispose();
    }
}

public sealed class ReplyMatcher
{
    private readonly (byte[] Pattern, byte[] Reply)[] _rules;
    private byte[] _tail = [];
    private readonly int _carry;
    private long _last = -1000;

    public ReplyMatcher(IReadOnlyList<CommandSpec> commands)
    {
        if (commands.Count is < 1 or > 64) throw new ArgumentException("请选择 1 至 64 条应答规则");
        _rules = commands.Select(c => (c.Pattern().Bytes, c.Build().Bytes)).ToArray();
        foreach (var rule in _rules)
        {
            if (rule.Pattern.Length is 0 or > 1024 || rule.Reply.Length == 0)
                throw new ArgumentException("匹配内容应为 1 至 1024 字节，回复内容不能为空");
            if (_rules.Any(x => rule.Reply.AsSpan().IndexOf(x.Pattern) >= 0))
                throw new ArgumentException("回复内容会再次触发已选规则，请修改后再启用");
        }
        _carry = _rules.Max(r => r.Pattern.Length) - 1;
    }

    public IEnumerable<byte[]> Feed(byte[] received, long now)
    {
        byte[] input = [.. _tail, .. received];
        int old = _tail.Length;
        _tail = input[^Math.Min(_carry, input.Length)..];
        if (now - _last < 100) yield break;
        foreach (var rule in _rules)
        {
            int start = Math.Max(0, old - rule.Pattern.Length + 1);
            if (input.AsSpan(start).IndexOf(rule.Pattern) < 0) continue;
            _last = now;
            yield return rule.Reply;
            yield break;
        }
    }
}
