using System.Buffers.Binary;
using System.Diagnostics;

namespace FluentUartAssist.Core;

public sealed record LyLinkLogicSlice(LogicCapture Wave, long Received, uint OverflowCount, int BufferPercent);

/// <summary>Incremental, bounded RLE receiver. A new overflow count starts an independent segment.</summary>
public sealed class LyLinkLogicStream
{
    private readonly int depth;
    private readonly int rate;
    private readonly Queue<(byte Level, int Count)> runs = new();
    private int headSkip, buffered, shift = -1;
    private uint extension, overflows;
    private byte value;
    private long total;
    public long Received => total;
    public int Buffered => buffered;
    public bool Partial => shift >= 0;

    public LyLinkLogicStream(int rate, int depth)
    {
        if (rate is < 1 or > 20_000_000 || depth is < 1 or > LyLinkLogic.WindowLimit)
            throw new ArgumentOutOfRangeException(nameof(depth));
        this.rate = rate;
        this.depth = depth;
    }

    public void Push(ReadOnlySpan<byte> bytes, uint overflowCount)
    {
        if (overflowCount != overflows)
        {
            runs.Clear();
            buffered = headSkip = 0;
            overflows = overflowCount;
            // Without the pending continuation's first byte, there is no way to recover its boundary.
            if (Partial) throw new InvalidDataException("数据缺失打断了一组波形，已停止。请降低采样率。");
        }
        foreach (byte item in bytes)
        {
            if (shift < 0)
            {
                value = (byte)(item & 15);
                if ((item >> 4) > 0) Append(item >> 4);
                else { shift = 0; extension = 0; }
                continue;
            }
            if (shift == 28 && (item & 240) != 0) throw new InvalidDataException("连续采样长度过大。");
            extension |= (uint)(item & 127) << shift;
            if ((item & 128) != 0) { shift += 7; continue; }
            if (extension == 0) throw new InvalidDataException("收到长度为零的采样。");
            Append(extension);
            shift = -1;
        }
    }

    private void Append(long count)
    {
        total = checked(total + count);
        if (count >= depth)
        {
            runs.Clear();
            buffered = headSkip = 0;
            count = depth;
        }
        runs.Enqueue((value, (int)count));
        buffered += (int)count;
        if (buffered <= depth) return;
        headSkip += buffered - depth;
        buffered = depth;
        while (headSkip >= runs.Peek().Count) headSkip -= runs.Dequeue().Count;
    }

    public LyLinkLogicSlice Snapshot(int bufferPercent)
    {
        if (buffered == 0) throw new InvalidOperationException("等待完整的采样数据。");
        byte previous = runs.Peek().Level;
        byte initial = previous;
        List<long>[] edges = [[], [], [], []];
        int position = -headSkip;
        foreach (var run in runs)
        {
            int changed = previous ^ run.Level;
            for (int pin = 0; changed != 0; pin++, changed >>= 1)
                if ((changed & 1) != 0) edges[pin].Add(position);
            position += run.Count;
            previous = run.Level;
        }
        return new(new(rate, buffered, edges.Select((e, i) => new LogicChannel(i,
            LyLinkLogic.Pin(i), (initial & (1 << i)) != 0, e.ToArray())).ToArray(), []),
            total, overflows, bufferPercent);
    }
}

public sealed partial class LyLinkClient
{
    /// <summary>The caller exclusively owns the local LY-Link until the restore command has returned.</summary>
    public LyLinkLogicSlice? StreamLogic(int rate, int depth, Action<LyLinkLogicSlice>? preview, CancellationToken token)
    {
        if (rate is < 10_000 or > 20_000_000 || depth is < 256 or > LyLinkLogic.WindowLimit)
            throw new ArgumentException("请检查流式采样率和窗口深度。");
        token.ThrowIfCancellationRequested();
        var command = new byte[8] { 0x80, 0x54, 0, 0, 0, 0, 0, 0 };
        BinaryPrimitives.WriteInt32LittleEndian(command.AsSpan(2), rate);
        bool restore = true;
        try
        {
            byte[] start;
            try { start = Read(command, 8); }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
            { restore = false; throw; }
            if (start[2] != 0)
            {
                restore = false;
                throw new InvalidOperationException($"设备拒绝实时采集（{start[2]}），请使用单次采集。");
            }
            int actual = checked((int)U32(start, 4));
            var stream = new LyLinkLogicStream(actual, depth);
            long previous = 0, shown = 0;
            int pressure = 0;
            while (!token.IsCancellationRequested)
            {
                var reply = Read([0x80, 0x55, 0xF0, 1, 1], 12);
                int count = U16(reply, 6);
                pressure = reply[5];
                if (count > 496 || count > reply.Length - 12 || pressure > 100)
                    throw new InvalidDataException("实时采集回复长度或缓冲状态异常。");
                stream.Push(reply.AsSpan(12, count), U32(reply, 8));
                if (reply[2] != 9)
                {
                    if (reply[2] != 5) throw new IOException($"设备端实时采集已中断（状态 {reply[2]}）。");
                    break;
                }
                if (preview != null && stream.Buffered > 1 && stream.Received != shown &&
                    Stopwatch.GetElapsedTime(previous).TotalMilliseconds >= 300)
                {
                    previous = Stopwatch.GetTimestamp();
                    shown = stream.Received;
                    preview(stream.Snapshot(pressure));
                }
                if (count < 400 && token.WaitHandle.WaitOne(6)) break;
            }
            return stream.Buffered == 0 ? null : stream.Snapshot(pressure);
        }
        finally
        {
            if (restore)
            {
                try { Read([0x80, 0x52, 1], 2); }
                catch (Exception ex) { throw new IOException("未能确认引脚恢复，请检查 LY-Link 连接。", ex); }
            }
        }
    }
}
