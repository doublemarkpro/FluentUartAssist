using System.Buffers.Binary;
using System.Diagnostics;

namespace FluentUartAssist.Core;

// Values are LY-Link wire codes. They are distinct from DSLogic's LogicCondition.
public enum LyLinkLogicTrigger : byte { Ignore, Rising, Falling, Either, High, Low }

public sealed record LyLinkLogicSettings(int Rate = 2_000_000, int Depth = 65_536, int PreTrigger = 20,
    int TimeoutMs = 3000, LyLinkLogicTrigger Dio = 0, LyLinkLogicTrigger Clk = 0,
    LyLinkLogicTrigger Rx = 0, LyLinkLogicTrigger Tx = 0)
{
    public LyLinkLogicTrigger[] Triggers => [Dio, Clk, Rx, Tx];
    public LyLinkLogicPattern? Pattern { get; init; }
    public bool ExtendedDepth { get; init; }
    public bool Triggered => Pattern != null || Triggers.Any(t => t != LyLinkLogicTrigger.Ignore);
    public int MaxDepth => ExtendedDepth ? LyLinkLogic.WindowLimit : 262_144;

    internal byte[] Command()
    {
        if (Rate is < 10_000 or > 20_000_000 || Depth < 256 || Depth > MaxDepth ||
            PreTrigger is < 0 or > 90 || TimeoutMs is < 100 or > 15_000 || Triggers.Any(t => !Enum.IsDefined(t)))
            throw new ArgumentException("请检查采样率、深度、触发条件、预触发比例与等待时间。");
        var packet = new byte[Pattern == null ? 21 : 32];
        packet[0] = 0x80;
        packet[1] = 0x50;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), Rate);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(6), Depth);
        int pin = 10;
        foreach (var trigger in Triggers) packet[pin++] = (byte)trigger;
        packet[14] = (byte)PreTrigger;
        packet[15] = 0; // Default pulls.
        packet[16] = 1; // Allow RLE. The status reply selects the actual encoding.
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(17), TimeoutMs);
        if (Pattern != null)
        {
            packet[16] |= 2;
            Pattern.Encode(packet, Rate, Triggers);
        }
        return packet;
    }
}

public sealed record LyLinkLogicProgress(string Phase, int Percent, byte? Pins = null);
public sealed record LyLinkLogicResult(LogicCapture Wave, string Encoding, int TransferBytes, byte? StopStatus);

public sealed partial class LyLinkClient
{
    /// <summary>Caller holds exclusive access through pin restoration. Never retry a lost start reply.</summary>
    public LyLinkLogicResult CaptureLogic(LyLinkLogicSettings settings,
        IProgress<LyLinkLogicProgress>? progress = null, CancellationToken token = default)
    {
        byte[] start = settings.Command();
        token.ThrowIfCancellationRequested();
        bool restore = false;
        Exception? captureError = null;
        LyLinkLogicResult result;
        byte? stop = null;
        try
        {
            byte[] ack;
            try { ack = Read(start, 12); }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidDataException)
            {
                restore = true; // The start may have reached the probe even when its reply was lost.
                throw;
            }
            if (ack[2] != 0) throw new InvalidOperationException($"LY-Link 拒绝逻辑采集，错误码 0x{ack[2]:X2}。请检查占用与固件版本。");
            restore = true;
            uint rate = U32(ack, 4), count = U32(ack, 8);
            if (rate is 0 or > 20_000_000 || count == 0 || count > settings.MaxDepth)
                throw new InvalidDataException("LY-Link 返回的实际采集参数无效。");
            // A slow, deep acquisition can itself take 26 s after the trigger.
            var limit = TimeSpan.FromMilliseconds(settings.TimeoutMs + 2000 + count * 1000d / rate);
            long started = Stopwatch.GetTimestamp();
            byte[] status;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(started) > limit) throw new TimeoutException("等待 LY-Link 完成逻辑采集超时。");
                status = Read([0x80, 0x51], 22);
                if (status[2] == 5) break;
                if (status[2] == 6) throw new TimeoutException("触发超时，未检测到匹配的边沿或电平。");
                if (status[2] >= 7) throw new InvalidOperationException($"逻辑采集未完成，设备状态 {status[2]}。");
                progress?.Report(new("等待触发与采样", Math.Min(100, (int)status[21]), status[4]));
                if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
            }
            rate = U32(status, 5);
            count = U32(status, 9);
            uint trigger = U32(status, 13), size = U32(status, 17);
            if (rate is 0 or > 20_000_000 || count == 0 || count > settings.MaxDepth ||
                status[3] > 1 || size == 0 || size > 4 * count ||
                status[3] == 0 && size != (count + 1) / 2 ||
                settings.Triggered && trigger >= count)
                throw new InvalidDataException("波形长度、触发点或采样格式无效。");

            byte[] data = new byte[size];
            int last = -1;
            for (int offset = 0; offset < data.Length;)
            {
                token.ThrowIfCancellationRequested();
                int n = Math.Min(504, data.Length - offset);
                byte[] request = [0x80, 0x53, 0, 0, 0, 0, (byte)n, (byte)(n >> 8)];
                BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(2), offset);
                var packet = Read(request, 4);
                int received = U16(packet, 2);
                if (received == 0 || received > n || received > packet.Length - 4)
                    throw new InvalidDataException($"波形回读不完整，已收到 {offset:N0} / {data.Length:N0} 字节。");
                packet.AsSpan(4, received).CopyTo(data.AsSpan(offset));
                offset += received;
                int percent = offset * 100 / data.Length;
                if (percent != last) progress?.Report(new("读取波形", last = percent, status[4]));
            }
            var wave = LyLinkLogic.Unpack(data, status[3], (int)count, (int)rate,
                settings.Triggered ? (int)trigger : null, token);
            token.ThrowIfCancellationRequested();
            result = new(wave, status[3] == 1 ? "RLE" : "Packed4", data.Length, null);
        }
        catch (Exception ex) { captureError = ex; throw; }
        finally
        {
            if (restore)
            {
                try
                {
                    var reply = Read([0x80, 0x52, 1], 2);
                    // The public example exposes this byte without defining success values.
                    if (reply.Length >= 3) stop = reply[2];
                }
                catch (Exception ex)
                {
                    string prior = captureError == null ? "" : captureError.Message + " ";
                    throw new IOException(prior + "无法确认 SWD / UART1 引脚恢复，请检查 LY-Link 连接。 " + ex.Message, ex);
                }
            }
        }
        return result with { StopStatus = stop };
    }
}

public sealed record LyLinkLogicStats(int Edges, double Duty, double? Frequency);

public static partial class LyLinkLogic
{
    public const int WindowLimit = 768 * 1024;
    public static string Pin(int id) => id switch
    {
        0 => "DIO", 1 => "CLK", 2 => "RX", 3 => "TX", _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    public static LogicCapture Unpack(ReadOnlySpan<byte> data, int encoding, int count, int rate, int? trigger,
        CancellationToken token = default)
    {
        if (count is < 1 or > WindowLimit || rate is < 1 or > 20_000_000 || trigger < 0 || trigger >= count ||
            encoding is not (0 or 1) || encoding == 0 && data.Length != (count + 1) / 2)
            throw new InvalidDataException("逻辑波形参数无效。");
        List<long>[] edges = [[], [], [], []];
        int position = 0, initial = 0, previous = 0;
        void Level(int value, int length)
        {
            if (length <= 0 || length > count - position) throw new InvalidDataException("RLE 游程长度无效。");
            if (position == 0) initial = previous = value;
            int change = previous ^ value;
            for (int ch = 0; change != 0; ch++, change >>= 1)
                if ((change & 1) != 0) edges[ch].Add(position);
            previous = value;
            position += length;
        }
        for (int i = 0; i < data.Length;)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            int b = data[i++];
            if (encoding == 0)
            {
                Level(b & 15, 1);
                if (position < count) Level(b >> 4, 1);
                continue;
            }
            int run = b >> 4;
            if (run == 0)
                for (int shift = 0; ; shift += 7)
                {
                    if (shift > 14 || i >= data.Length) throw new InvalidDataException("RLE 变长计数损坏。");
                    int v = data[i++];
                    run |= (v & 127) << shift;
                    if ((v & 128) == 0) break;
                }
            Level(b & 15, run);
        }
        if (position != count) throw new InvalidDataException("波形解压后的样点总数与声明不符。");
        return new(rate, count, edges.Select((e, ch) =>
            new LogicChannel(ch, Pin(ch), (initial & (1 << ch)) != 0, e.ToArray())).ToArray(), [])
        { TriggerSample = trigger };
    }

    public static LyLinkLogicStats Measure(LogicCapture wave, int id)
    {
        var c = wave.Channel(id);
        long high = 0, start = 0;
        bool level = c.Initial;
        foreach (long edge in c.Edges)
        {
            if (level) high += edge - start;
            start = edge;
            level = !level;
        }
        if (level) high += wave.Count - start;
        int first = c.Initial ? 1 : 0;
        int intervals = (c.Edges.Length - first - 1) / 2;
        double? hz = intervals > 0 ? wave.Rate * (double)intervals /
            (c.Edges[first + 2 * intervals] - c.Edges[first]) : null;
        return new(c.Edges.Length, high * 100d / wave.Count, hz);
    }
}
