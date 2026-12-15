using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace FluentUartAssist.Core;

public sealed class DeviceException(byte code) : IOException($"从站异常 0x{code:X2} · " + (code switch
{
    1 => "非法功能", 2 => "非法地址", 3 => "非法数据值", 4 => "设备故障",
    5 => "已确认", 6 => "设备忙", 8 => "存储奇偶校验错误", 10 => "网关路径不可用",
    11 => "目标无响应", _ => "请查阅设备手册"
}))
{
    public byte Code => code;
}

public abstract class ModbusClient : IDisposable
{
    private int _active;
    private ushort _transaction;
    public byte[] LastTx { get; private set; } = [];
    public byte[] LastRx { get; protected set; } = [];
    public virtual bool IsBroken => false;
    public virtual void Dispose() { }

    public async Task<byte[]> ExecuteAsync(ModbusRequest request, int timeoutMs, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref _active, 1) != 0) throw new InvalidOperationException("上一条请求尚未完成。");
        try
        {
            LastTx = LastRx = [];
            token.ThrowIfCancellationRequested();
            byte[] body = request.Body();
            if (request.Mode != ModbusMode.Tcp && body[0] == 0) throw new ArgumentException("主站模式不允许广播写入。");
            var cmd = request with { Transaction = (++_transaction).ToString() };
            LastTx = cmd.Encode(body);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeoutMs);
            try
            {
                LastRx = await ExchangeAsync(cmd, body, deadline.Token).ConfigureAwait(false);
                return Parse(cmd, body, LastTx, LastRx);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            { throw new TimeoutException($"等待响应超时 · {timeoutMs} ms"); }
        }
        finally { Volatile.Write(ref _active, 0); }
    }

    protected abstract Task<byte[]> ExchangeAsync(ModbusRequest cmd, byte[] body, CancellationToken token);

    internal static byte[] Parse(ModbusRequest cmd, byte[] body, byte[] tx, byte[] rx)
    {
        byte[] reply;
        if (cmd.Mode == ModbusMode.Rtu)
        {
            if (rx.Length is < 5 or > 256) throw new InvalidDataException("RTU 帧长度错误。");
            if (!Checksums.Calculate(rx[..^2], Checksum.Modbus).AsSpan().SequenceEqual(rx.AsSpan(^2)))
                throw BusFrame.InvalidChecksum(BusResult.Crc);
            reply = rx[..^2];
        }
        else if (cmd.Mode == ModbusMode.Ascii)
        {
            if (rx.Length is < 11 or > 513 || rx[0] != ':' || rx[^2] != '\r' || rx[^1] != '\n')
                throw new InvalidDataException("ASCII 帧边界错误。");
            byte[] data;
            try { data = Convert.FromHexString(Encoding.ASCII.GetString(rx, 1, rx.Length - 3)); }
            catch (FormatException) { throw new InvalidDataException("ASCII 帧含无效十六进制数据。"); }
            if (Checksums.Calculate(data, Checksum.Sum8)[0] != 0) throw BusFrame.InvalidChecksum(BusResult.Lrc);
            reply = data[..^1];
        }
        else
        {
            if (rx.Length is < 9 or > 260 || !tx.AsSpan(0, 4).SequenceEqual(rx.AsSpan(0, 4))
                || BinaryPrimitives.ReadUInt16BigEndian(rx.AsSpan(4)) != rx.Length - 6)
                throw new InvalidDataException("TCP 事务号、协议或长度不符。");
            reply = rx[6..];
        }
        if (reply[0] != body[0]) throw new InvalidDataException("响应的从站地址不符。");
        if (reply[1] == (cmd.Function | 128) && reply.Length == 3) throw new DeviceException(reply[2]);
        if (reply[1] != cmd.Function) throw new InvalidDataException("响应功能码不符。");
        if (cmd.Function == 43)
        {
            if (reply.Length < 8 || reply[2] != 14 || reply[3] != body[3] || reply[7] == 0 ||
                ModbusIdentity.Length(reply) != reply.Length ||
                body[3] == 4 && (reply[7] != 1 || reply[8] != body[4]))
                throw new InvalidDataException("设备标识响应不完整或对象不符。");
            return reply[2..];
        }
        if (cmd.Function is 8 or 17)
        {
            if (cmd.Function == 8 ? !reply.AsSpan().SequenceEqual(body) : reply.Length < 5 || reply[2] != reply.Length - 3)
                throw new InvalidDataException("诊断或服务器 ID 响应不符。");
            return cmd.Function == 8 ? reply[4..] : reply[3..];
        }
        if (cmd.Write && cmd.Function != 23)
        {
            if (!body.AsSpan(0, cmd.Function == 22 ? 8 : 6).SequenceEqual(reply)) throw new InvalidDataException("写入确认与请求不一致。");
            return [];
        }
        int count = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(4));
        int bytes = cmd.Function < 3 ? (count + 7) / 8 : count * 2;
        if (reply[2] != bytes || reply.Length != 3 + bytes) throw new InvalidDataException("响应数据长度与读取数量不符。");
        return reply[3..];
    }
}

public sealed class SerialModbusClient(SerialSession session, TrafficLog log) : ModbusClient
{
    public override bool IsBroken => session.Completion.IsCompleted;

    protected override async Task<byte[]> ExchangeAsync(ModbusRequest cmd, byte[] body, CancellationToken token)
    {
        if (cmd.Mode == ModbusMode.Tcp || session.Options.IsLocal) throw new InvalidOperationException("请选择物理串口或模拟设备。");
        // Allow at least 3.5 character times before sending the next RTU request.
        await Task.Delay(Math.Max(2, (int)Math.Ceiling(38500d / session.Options.BaudRate)), token).ConfigureAwait(false);
        var chunks = Channel.CreateBounded<byte[]>(64);
        List<byte> buffer = [];
        bool sent = false;
        void Receive(TrafficEntry row)
        {
            // TX is committed by the serial worker before it can publish a reply.
            if (row.Direction == Direction.TX && row.Bytes.AsSpan().SequenceEqual(LastTx)) sent = true;
            if (sent && row.Direction == Direction.RX && !chunks.Writer.TryWrite(row.Bytes))
                chunks.Writer.TryComplete(new IOException("串口数据过多。"));
        }

        log.Appended += Receive;
        try
        {
            await session.SendAsync(LastTx, token).ConfigureAwait(false);
            while (true)
            {
                byte[] chunk = await chunks.Reader.ReadAsync(token).ConfigureAwait(false);
                foreach (var b in chunk)
                {
                    if (cmd.Mode == ModbusMode.Ascii)
                    {
                        if (b == ':') buffer.Clear();
                        else if (buffer.Count == 0) continue;
                        buffer.Add(b);
                        if (b == '\n') return buffer.ToArray();
                        if (buffer.Count >= 513) throw new InvalidDataException("ASCII 帧过长。");
                        continue;
                    }
                    buffer.Add(b);
                    if (buffer.Count < 3) continue;
                    if (buffer.Count > 256) throw new InvalidDataException("RTU 响应过长。");
                    int length = buffer[1] switch
                    {
                        >= 128 => 5, >= 1 and <= 4 or 17 or 23 => buffer[2] + 5, 22 => 10,
                        43 => ModbusIdentity.Length(buffer) + 2, _ => 8
                    };
                    if (buffer.Count == length) return buffer.ToArray();
                }
            }
        }
        finally
        {
            log.Appended -= Receive;
            LastRx = buffer.ToArray();
        }
    }
}

// The demo runs through the same request encoder and response validator, without opening a port.
public sealed class DemoModbusClient : ModbusClient
{
    private readonly Dictionary<(int Unit, int Table, int Address), ushort> _values = [];
    private int _reads;

    protected override async Task<byte[]> ExchangeAsync(ModbusRequest cmd, byte[] body, CancellationToken token)
    {
        await Task.Delay(24, token).ConfigureAwait(false);
        int start = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2));
        int count = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(4));
        int table = cmd.Function switch { 5 or 15 => 1, 6 or 16 => 3, _ => cmd.Function };
        (int, int, int) Key(int i) => (body[0], table, start + i);
        if (cmd.Write)
        {
            int n = cmd.Function < 15 ? 1 : count;
            for (int i = 0; i < n; i++)
                _values[Key(i)] = cmd.Function switch
                {
                    5 => (ushort)(count == 0 ? 0 : 1),
                    6 => (ushort)count,
                    15 => (ushort)(body[7 + i / 8] >> (i % 8) & 1),
                    _ => BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(7 + 2 * i))
                };
            return cmd.Encode(body[..6]);
        }
        var data = new byte[table < 3 ? (count + 7) / 8 : count * 2];
        for (int i = 0; i < count; i++)
        {
            int a = start + i;
            if (!_values.TryGetValue(Key(i), out var value))
                value = table < 3 ? (ushort)(a % 2) : (ushort)(a switch
                {
                    0 => 0, 1 => 0x41CC, 2 => (ushort)(555 + 30 * Math.Sin(_reads / 6.0)),
                    3 => (ushort)(1500 + _reads % 60), 4 => 0x4140, 5 => 0, 6 => 5, _ => (ushort)a
                });
            if (table < 3) data[i / 8] |= (byte)(value << (i % 8));
            else BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2 * i), value);
        }
        _reads++;
        return cmd.Encode([body[0], body[1], (byte)data.Length, .. data]);
    }
}
