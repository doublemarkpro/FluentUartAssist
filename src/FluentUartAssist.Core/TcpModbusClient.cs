using System.Buffers.Binary;
using System.Net.Sockets;

namespace FluentUartAssist.Core;

public sealed class TcpModbusClient : ModbusClient
{
    private readonly TcpClient _socket = new() { NoDelay = true };
    private bool _broken;
    private TcpModbusClient() { }
    public override bool IsBroken => _broken;

    public static async Task<TcpModbusClient> ConnectAsync(string host, int port, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535) throw new ArgumentException("请检查主机名和端口号。");
        var link = new TcpModbusClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(5000);
        try
        {
            await link._socket.ConnectAsync(host.Trim(), port, deadline.Token).ConfigureAwait(false);
            return link;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            link.Dispose();
            throw new TimeoutException("TCP 连接超时。");
        }
        catch { link.Dispose(); throw; }
    }

    protected override async Task<byte[]> ExchangeAsync(ModbusRequest cmd, byte[] body, CancellationToken token)
    {
        if (cmd.Mode != ModbusMode.Tcp || IsBroken) throw new InvalidOperationException("请重新连接 TCP。");
        var frame = new byte[260];
        int n = 0;
        try
        {
            var stream = _socket.GetStream();
            await stream.WriteAsync(LastTx, token).ConfigureAwait(false);
            async Task Receive(int end)
            {
                while (n < end)
                {
                    int read = await stream.ReadAsync(frame.AsMemory(n, end - n), token).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("TCP 连接被对端关闭。");
                    n += read;
                }
            }
            await Receive(6);
            int length = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4));
            if (length is < 3 or > 254 || !frame.AsSpan(0, 4).SequenceEqual(LastTx.AsSpan(0, 4)))
                throw new InvalidDataException("MBAP 事务号、协议或长度不符。");
            await Receive(6 + length);
            return frame[..n];
        }
        catch
        {
            LastRx = frame[..n];
            // A late response must never be consumed by the next request.
            Dispose();
            throw;
        }
    }

    public override void Dispose()
    {
        _broken = true;
        _socket.Dispose();
    }
}
