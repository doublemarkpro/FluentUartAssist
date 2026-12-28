using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MQTTnet;
using MQTTnet.Formatter;

namespace FluentUartAssist.Core;

public enum NetworkMode { Client, Server, Udp, Mqtt }
public sealed record NetworkOptions(NetworkMode Mode, string Host, int Port,
    string LocalAddress = "127.0.0.1", int LocalPort = 0, string Subscription = "",
    string User = "", string Password = "", bool Tls = false, string ClientId = "");
public sealed record NetworkEvent(DateTime Time, string Endpoint, Direction? Direction, byte[] Bytes, string Status);

public sealed class NetworkSession
{
    private readonly ConcurrentDictionary<string, TcpClient> _peers = new();
    private readonly Lock _gate = new();
    private readonly Queue<NetworkEvent> _events = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NetworkMode _mode;
    private readonly string _host;
    private readonly int _port;
    private readonly CancellationToken _token;
    private TcpClient? _client;
    private UdpClient? _udp;
    private IMqttClient? _mqtt;
    private long _rx, _tx, _skipped;
    private int _queued;
    public Task Ready => _ready.Task;
    public Task Completion { get; }
    public IPEndPoint? Local { get; private set; }
    public string[] Peers => _peers.Keys.Order().ToArray();
    public long Received => Interlocked.Read(ref _rx);
    public long Sent => Interlocked.Read(ref _tx);
    public long Skipped => Interlocked.Read(ref _skipped);

    private readonly BenchRecorder? _recorder;
    public NetworkSession(NetworkOptions options, CancellationToken token, BenchRecorder? recorder = null)
    {
        _recorder = recorder;
        _token = token;
        _mode = options.Mode;
        _host = options.Host;
        _port = options.Port;
        Completion = Task.Run(() => Run(options));
    }

    private void Enqueue(string endpoint, Direction? direction, byte[] bytes, string status = "")
    {
        lock (_gate)
        {
            while (_events.Count > 0 && (_events.Count >= 1000 || _queued + bytes.Length > 2 * 1024 * 1024))
            {
                _queued -= _events.Dequeue().Bytes.Length;
                Interlocked.Increment(ref _skipped);
            }
            var entry = new NetworkEvent(DateTime.Now, endpoint, direction, bytes, status);
            _recorder?.Network(entry);
            _events.Enqueue(entry);
            _queued += bytes.Length;
            if (direction == Direction.RX) Interlocked.Add(ref _rx, bytes.Length);
            if (direction == Direction.TX) Interlocked.Add(ref _tx, bytes.Length);
        }
    }

    public NetworkEvent[] Drain()
    {
        lock (_gate)
        {
            var events = _events.ToArray();
            _events.Clear();
            _queued = 0;
            return events;
        }
    }

    private async Task Run(NetworkOptions options)
    {
        try
        {
            if (_mode != NetworkMode.Server && (_port is < 1 or > 65535 || string.IsNullOrWhiteSpace(_host)))
                throw new ArgumentException("请检查目标地址和端口。");
            if (_mode == NetworkMode.Mqtt) await Broker(options);
            else if (_mode == NetworkMode.Client)
            {
                using var tcp = new TcpClient { NoDelay = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await tcp.ConnectAsync(_host, _port, timeout.Token);
                Local = (IPEndPoint)tcp.Client.LocalEndPoint!;
                _client = tcp;
                _ready.TrySetResult();
                await Receive(tcp, tcp.Client.RemoteEndPoint!.ToString()!);
            }
            else
            {
                if (!IPAddress.TryParse(options.LocalAddress, out var address)) throw new ArgumentException("请填写本机 IP 地址。");
                var local = new IPEndPoint(address, options.LocalPort);
                if (_mode == NetworkMode.Server) await Serve(local);
                else
                {
                    using var udp = new UdpClient(local);
                    Local = (IPEndPoint)udp.Client.LocalEndPoint!;
                    _udp = udp;
                    _ready.TrySetResult();
                    while (true)
                    {
                        var result = await udp.ReceiveAsync(_token);
                        Enqueue(result.RemoteEndPoint.ToString(), Direction.RX, result.Buffer);
                    }
                }
            }
        }
        catch (Exception) when (_token.IsCancellationRequested) { _ready.TrySetCanceled(_token); }
        catch (Exception ex)
        {
            string reason = ex is OperationCanceledException ? "连接超时" : ex.Message;
            if (!_ready.TrySetException(new IOException(reason, ex))) Enqueue("", null, [], reason);
        }
    }

    private async Task Receive(TcpClient tcp, string key)
    {
        try
        {
            var stream = tcp.GetStream();
            byte[] buffer = new byte[16384];
            while (true)
            {
                int n = await stream.ReadAsync(buffer, _token);
                if (n == 0) return;
                Enqueue(key, Direction.RX, buffer[..n]);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_token.IsCancellationRequested) Enqueue(key, null, [], ex.Message);
        }
        finally
        {
            _peers.TryRemove(key, out _);
            Enqueue(key, null, [], "连接已关闭");
            tcp.Dispose();
        }
    }

    private async Task Serve(IPEndPoint local)
    {
        using var listener = new TcpListener(local);
        listener.Start();
        Local = (IPEndPoint)listener.LocalEndpoint;
        _ready.TrySetResult();
        List<Task> clients = [];
        try
        {
            while (true)
            {
                var peer = await listener.AcceptTcpClientAsync(_token);
                var key = peer.Client.RemoteEndPoint!.ToString()!;
                if (_peers.Count >= 32 || !_peers.TryAdd(key, peer))
                {
                    peer.Dispose();
                    Enqueue(key, null, [], "连接数已达上限或地址重复");
                    continue;
                }
                Enqueue(key, null, [], "客户端已接入");
                clients.RemoveAll(t => t.IsCompleted);
                clients.Add(Receive(peer, key));
            }
        }
        finally
        {
            listener.Stop();
            foreach (var peer in _peers.Values) peer.Dispose();
            await Task.WhenAll(clients);
        }
    }

    private async Task Broker(NetworkOptions options)
    {
        string[] topics = MqttSubscriptions.Parse(options.Subscription);
        var factory = new MqttClientFactory();
        using var mqtt = factory.CreateMqttClient();
        var builder = new MqttClientOptionsBuilder().WithTcpServer(_host, _port)
            .WithProtocolVersion(MqttProtocolVersion.V311).WithTimeout(TimeSpan.FromSeconds(10))
            .WithClientId(options.ClientId.Length == 0 ? "FUA-" + Guid.NewGuid().ToString("N")[..16] : options.ClientId);
        if (options.User.Length > 0) builder.WithCredentials(options.User, options.Password);
        if (options.Tls) builder.WithTlsOptions(t => t.UseTls(true));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mqtt.DisconnectedAsync += e => { closed.TrySetResult(); return Task.CompletedTask; };
        mqtt.ApplicationMessageReceivedAsync += e =>
        {
            var m = e.ApplicationMessage;
            if (m.Payload.Length > 1024 * 1024) Enqueue(m.Topic, null, [], "已忽略超过 1 MiB 的消息");
            else Enqueue(m.Topic, Direction.RX, m.Payload.ToArray());
            return Task.CompletedTask;
        };
        var result = await mqtt.ConnectAsync(builder.Build(), _token);
        if (result.ResultCode != MqttClientConnectResultCode.Success) throw new IOException(result.ResultCode.ToString());
        try
        {
            if (topics.Length > 0)
            {
                var request = factory.CreateSubscribeOptionsBuilder();
                foreach (string topic in topics) request.WithTopicFilter(topic);
                var sub = await mqtt.SubscribeAsync(request.Build(), _token);
                if (sub.Items.Count != topics.Length) throw new IOException("订阅确认数量不符，已断开连接。");
                foreach (var item in sub.Items)
                    if ((int)item.ResultCode >= 128)
                        throw new IOException($"服务器拒绝订阅「{item.TopicFilter.Topic}」，请检查主题和权限。");
            }
            _mqtt = mqtt;
            _ready.TrySetResult();
            await closed.Task.WaitAsync(_token);
            Enqueue(_host, null, [], "MQTT 连接已关闭");
        }
        finally
        {
            using var timeout = new CancellationTokenSource(1500);
            if (mqtt.IsConnected) await mqtt.DisconnectAsync(new(), timeout.Token);
        }
    }

    private sealed class Destination(NetworkSession session, string target) : IPacketSender
    {
        public Task SendAsync(byte[] data, CancellationToken token = default) => session.SendAsync(data, target, token);
    }

    public IPacketSender To(string target) => new Destination(this, target);

    public async Task SendAsync(byte[] data, string target = "", CancellationToken token = default)
    {
        if (!Ready.IsCompletedSuccessfully || Completion.IsCompleted) throw new InvalidOperationException("连接未就绪。");
        if (data.Length is 0 or > Packet.MaxLength) throw new ArgumentException("请输入 1 至 65536 字节的数据。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token, token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        string address = $"{_host}:{_port}";
        switch (_mode)
        {
            case NetworkMode.Client:
                await _client!.GetStream().WriteAsync(data, ct);
                break;
            case NetworkMode.Server:
                var peers = _peers.Where(p => target == "" || p.Key == target).ToArray();
                if (peers.Length == 0) throw new IOException("没有匹配的在线客户端。");
                await Task.WhenAll(peers.Select(async p =>
                {
                    await p.Value.GetStream().WriteAsync(data, ct);
                    Enqueue(p.Key, Direction.TX, data);
                }));
                return;
            case NetworkMode.Udp:
                if (data.Length > 65507) throw new ArgumentException("单个 UDP 数据报最多 65507 字节。");
                await _udp!.SendAsync(data.AsMemory(), _host, _port, ct);
                break;
            case NetworkMode.Mqtt:
                if (string.IsNullOrWhiteSpace(target) || target.IndexOfAny(['#', '+']) >= 0) throw new ArgumentException("请填写不含通配符的发布主题。");
                var result = await _mqtt!.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(target).WithPayload(data).Build(), ct);
                if (!result.IsSuccess) throw new IOException(result.ReasonCode.ToString());
                address = target;
                break;
        }
        Enqueue(address, Direction.TX, data);
    }
}
