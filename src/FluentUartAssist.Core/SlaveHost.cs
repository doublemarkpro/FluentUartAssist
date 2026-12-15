using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace FluentUartAssist.Core;

public sealed record SlaveTraffic(DateTime Time, string Peer, byte? Unit, byte? Function, byte[] Request, byte[] Reply,
    string Result, byte ExceptionCode)
{
    public string Description => $"{Time:HH:mm:ss.fff}   ·   {Peer}   ·   站 {Unit}   FC {Function:X2}   ·   {Result}";
    public string Detail => $"{Time:yyyy-MM-dd}   {Description}\nRX   {Packet.FormatHex(Request)}\nTX   {(Reply.Length == 0 ? "—" : Packet.FormatHex(Reply))}";
}

public sealed record SlaveCounters(long Total, long Responded, long Exceptions, long Silent, int Connections);

public sealed partial class SlaveHost : IAsyncDisposable
{
    private readonly SlaveStations _bank;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _history = new();
    private readonly Queue<SlaveTraffic> _frames = [];
    private long _total, _sent, _exceptions;
    private int _clients;
    private int _disposed;
    public IPEndPoint? Endpoint { get; private set; }
    public Task Completion { get; private set; } = Task.CompletedTask;
    public Exception? Failure { get; private set; }
    private SlaveHost(SlaveStations bank) => _bank = bank;

    public SlaveCounters Counters
    {
        get { lock (_history) return new(_total, _sent, _exceptions, _total - _sent, Volatile.Read(ref _clients)); }
    }
    public SlaveTraffic[] Recent() { lock (_history) return _frames.Reverse().ToArray(); }
    public void Clear()
    {
        lock (_history) { _frames.Clear(); _total = _sent = _exceptions = 0; }
    }

    private void Record(string peer, byte[] body, byte[] request, byte[] reply, string result, byte exception = 0)
    {
        lock (_history)
        {
            _total++;
            if (reply.Length != 0) _sent++;
            if (exception != 0) _exceptions++;
            if (_frames.Count >= 200) _frames.Dequeue();
            _frames.Enqueue(new(DateTime.Now, peer, body.Length > 0 ? body[0] : null, body.Length > 1 ? body[1] : null,
                request, reply, result, exception));
        }
    }

    public static SlaveHost Listen(SlaveStations bank, IPAddress address, int port)
    {
        var listener = new TcpListener(address, port);
        try
        {
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(16);
            var host = new SlaveHost(bank) { Endpoint = (IPEndPoint)listener.LocalEndpoint };
            host.Completion = Task.Run(() => host.Run(token => host.Accept(listener, token)));
            return host;
        }
        catch { listener.Stop(); throw; }
    }

    private async Task Run(Func<CancellationToken, Task> serve)
    {
        using var motion = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var animation = _bank.RunSignals(motion.Token);
        try { await serve(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Failure = ex; }
        finally { motion.Cancel(); await animation.ConfigureAwait(false); }
    }

    private async Task Accept(TcpListener listener, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                connections.RemoveAll(t => t.IsCompleted);
                if (connections.Count >= 16) { client.Dispose(); continue; }
                connections.Add(Serve(client, linked.Token));
            }
        }
        finally
        {
            listener.Stop();
            linked.Cancel();
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task Serve(TcpClient client, CancellationToken token)
    {
        Interlocked.Increment(ref _clients);
        using (client)
        try
        {
            client.NoDelay = true;
            string peer = client.Client.RemoteEndPoint?.ToString() ?? "TCP";
            var stream = client.GetStream();
            var header = new byte[6];
            while (!token.IsCancellationRequested)
            {
                if (await stream.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) == 0) return;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(5000);
                await stream.ReadExactlyAsync(header.AsMemory(1), deadline.Token).ConfigureAwait(false);
                int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                if (header[2] != 0 || header[3] != 0 || size is < 2 or > 254)
                {
                    Record(peer, [], header.ToArray(), [], "MBAP 协议或长度错误 · 已断开");
                    return;
                }
                byte[] body = new byte[size];
                await stream.ReadExactlyAsync(body, deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(Timeout.Infinite);
                token.ThrowIfCancellationRequested();
                await Respond(peer, ModbusMode.Tcp, body, [.. header, .. body], async (reply, ct) =>
                {
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    write.CancelAfter(5000);
                    await stream.WriteAsync(reply, write.Token).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        finally { Interlocked.Decrement(ref _clients); }
    }

    private async Task Respond(string peer, ModbusMode mode, byte[] body, byte[] request,
        Func<byte[], CancellationToken, Task> send, CancellationToken token)
    {
        var response = _bank.Process(body, mode != ModbusMode.Tcp);
        if (response.Silent) { Record(peer, body, request, [], response.Status); return; }
        int transaction = mode == ModbusMode.Tcp ? BinaryPrimitives.ReadUInt16BigEndian(request) : 0;
        var wire = new ModbusRequest(mode, 0, "", "", "", transaction.ToString()).Encode(response.Body);
        if (response.Corrupt)
        {
            if (mode == ModbusMode.Rtu) wire[^1] ^= 1;
            if (mode == ModbusMode.Ascii) wire[^3] = wire[^3] == '0' ? (byte)'1' : (byte)'0';
        }
        try
        {
            if (response.Delay > 0) await Task.Delay(response.Delay, token).ConfigureAwait(false);
            await send(wire, token).ConfigureAwait(false);
            Record(peer, body, request, wire, response.Status, response.ExceptionCode);
        }
        catch
        {
            Record(peer, body, request, [], response.Status + " · 回复未送达");
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stop.Cancel();
            await Completion.ConfigureAwait(false);
            _stop.Dispose();
        }
        else await Completion.ConfigureAwait(false);
    }
}
