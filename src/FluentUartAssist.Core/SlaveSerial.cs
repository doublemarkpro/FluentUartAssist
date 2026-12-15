using System.Text;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

internal sealed class SlaveFramer(ModbusMode mode)
{
    private readonly List<byte> _buffer = [];
    private bool _overflow;
    public bool Pending => _buffer.Count > 0;
    public byte[] Flush()
    {
        byte[] frame = _buffer.ToArray();
        _buffer.Clear();
        _overflow = false;
        return frame;
    }

    public IEnumerable<byte[]> Append(byte[] bytes)
    {
        foreach (byte b in bytes)
        {
            if (mode == ModbusMode.Ascii)
            {
                if (b == ':') { _buffer.Clear(); _overflow = false; }
                else if (!Pending) continue;
                if (_buffer.Count < 514) _buffer.Add(b);
                if (b == '\n') yield return Flush();
                continue;
            }
            if (_overflow) continue;
            _buffer.Add(b);
            if (_buffer.Count > 256) { _overflow = true; continue; }
            if (_buffer.Count < 4) continue;
            int size = _buffer[1] switch
            {
                >= 1 and <= 6 or 8 => 8,
                17 => 4,
                43 => 7,
                15 or 16 when _buffer.Count >= 7 => 9 + _buffer[6],
                22 => 10,
                23 when _buffer.Count >= 11 => 13 + _buffer[10],
                _ => -1
            };
            if (_buffer.Count == size) yield return Flush();
        }
    }

    public static byte[] Decode(ModbusMode mode, byte[] frame)
    {
        if (mode == ModbusMode.Rtu)
        {
            if (frame.Length is < 4 or > 256 ||
                !Checksums.Calculate(frame[..^2], Checksum.Modbus).AsSpan().SequenceEqual(frame.AsSpan(^2))) return [];
            return frame[..^2];
        }
        if (frame.Length is < 9 or > 513 || frame[0] != ':' || frame[^2] != '\r' || frame[^1] != '\n') return [];
        try
        {
            var data = Convert.FromHexString(Encoding.ASCII.GetString(frame, 1, frame.Length - 3));
            return Checksums.Calculate(data, Checksum.Sum8)[0] == 0 ? data[..^1] : [];
        }
        catch (FormatException) { return []; }
    }
}

public sealed partial class SlaveHost
{
    public static SlaveHost ListenSerial(SlaveStations bank, ModbusMode mode, SerialSession session, TrafficLog log)
    {
        if (mode is not (ModbusMode.Rtu or ModbusMode.Ascii) || session.Options.IsLocal || session.Completion.IsCompleted)
            throw new ArgumentException("请选择 RTU 或 ASCII 并连接物理串口。");
        if (mode == ModbusMode.Rtu && session.Options.DataBits != 8)
            throw new ArgumentException("RTU 需要 8 数据位。");
        var host = new SlaveHost(bank);
        host.Completion = host.Run(token => host.ServeSerial(mode, session, log, token));
        return host;
    }

    private async Task ServeSerial(ModbusMode mode, SerialSession session, TrafficLog log, CancellationToken token)
    {
        var chunks = Channel.CreateBounded<byte[]>(128);
        void Receive(TrafficEntry row)
        {
            if (row.Direction == Direction.RX && !chunks.Writer.TryWrite(row.Bytes))
                chunks.Writer.TryComplete(new IOException("从站串口接收队列已满，已停止监听。"));
        }
        log.Appended += Receive;
        using var done = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var pump = Pump(done.Token);
            await Task.WhenAny(session.Completion, pump).ConfigureAwait(false);
            if (session.Completion.IsCompleted) done.Cancel();
            await pump.ConfigureAwait(false);
        }
        finally
        {
            log.Appended -= Receive;
            done.Cancel();
        }

        async Task Pump(CancellationToken ct)
        {
            var framer = new SlaveFramer(mode);
            int gap = mode == ModbusMode.Ascii ? 1000 : Math.Max(8, (int)Math.Ceiling(38500d / session.Options.BaudRate));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                byte[] data;
                if (!framer.Pending) data = await chunks.Reader.ReadAsync(ct).ConfigureAwait(false);
                else
                {
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    silence.CancelAfter(gap);
                    try { data = await chunks.Reader.ReadAsync(silence.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ProcessFrame(framer.Flush(), ct).ConfigureAwait(false);
                        continue;
                    }
                }
                foreach (var frame in framer.Append(data)) await ProcessFrame(frame, ct).ConfigureAwait(false);
            }
        }

        async Task ProcessFrame(byte[] frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = SlaveFramer.Decode(mode, frame);
            if (body.Length == 0)
            {
                Record(session.Options.PortName, [], frame, [], mode == ModbusMode.Rtu ? "CRC 或帧长度错误" : "LRC 或 ASCII 格式错误");
                return;
            }
            if (mode == ModbusMode.Rtu)
                await Task.Delay(Math.Max(2, (int)Math.Ceiling(38500d / session.Options.BaudRate)), ct).ConfigureAwait(false);
            await Respond(session.Options.PortName, mode, body, frame, session.SendAsync, ct).ConfigureAwait(false);
        }
    }
}
