using System.IO.Ports;

namespace FluentUartAssist.Core;

public sealed record PortOptions(string PortName, int BaudRate = 115200, int DataBits = 8,
    Parity Parity = Parity.None, StopBits StopBits = StopBits.One, Handshake Handshake = Handshake.None)
{
    public const string Local = "本地回环";
    public bool IsLocal => PortName == Local;
    public string Summary => $"{DataBits}-{Parity.ToString()[0]}-{(StopBits == StopBits.OnePointFive ? "1.5" : ((int)StopBits).ToString())}";
    public static string[] Available() => [.. SerialPort.GetPortNames()
        .Where(n => n.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(n.AsSpan(3), out _))
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];
}

internal interface ISerialDevice : IDisposable
{
    void Open();
    int ReadAvailable(byte[] bytes);
    void Write(byte[] bytes);
}

internal sealed class ComDevice(PortOptions options) : ISerialDevice
{
    private readonly SerialPort _port = new(options.PortName, options.BaudRate, options.Parity, options.DataBits, options.StopBits)
    {
        Handshake = options.Handshake,
        ReadBufferSize = 64 * 1024,
        ReadTimeout = 150,
        WriteTimeout = 2000
    };

    public void Open() => _port.Open();
    public int ReadAvailable(byte[] bytes)
    {
        int count = Math.Min(_port.BytesToRead, bytes.Length);
        return count == 0 ? 0 : _port.Read(bytes, 0, count);
    }
    public void Write(byte[] bytes) => _port.Write(bytes, 0, bytes.Length);
    public void Dispose() => _port.Dispose();
}

internal sealed class LocalEcho : ISerialDevice
{
    private readonly Queue<byte> _data = new();
    public void Open() { }
    public int ReadAvailable(byte[] bytes)
    {
        int count = Math.Min(bytes.Length, _data.Count);
        for (int i = 0; i < count; i++) bytes[i] = _data.Dequeue();
        return count;
    }
    public void Write(byte[] bytes) { foreach (var b in bytes) _data.Enqueue(b); }
    public void Dispose() => _data.Clear();
}

/// <summary>Only the worker owns the device. A session is never reopened or reused.</summary>
public sealed class SerialSession : IAsyncDisposable
{
    private readonly record struct WriteRequest(byte[] Data, TaskCompletionSource Completion);
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TrafficLog _log;
    private readonly Task _worker;
    private WriteRequest? _write;
    private bool _closing;

    public PortOptions Options { get; }
    public Task Completion => _worker;
    public Exception? Failure { get; private set; }

    private SerialSession(PortOptions options, TrafficLog log, Func<ISerialDevice> create)
    {
        Options = options;
        _log = log;
        _worker = Task.Factory.StartNew(() => Run(create), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public static Task<SerialSession> ConnectAsync(PortOptions options, TrafficLog log) =>
        ConnectAsync(options, log, () => options.IsLocal ? new LocalEcho() : new ComDevice(options));

    internal static async Task<SerialSession> ConnectAsync(PortOptions options, TrafficLog log, Func<ISerialDevice> create)
    {
        var session = new SerialSession(options, log, create);
        try
        {
            await session._opened.Task.ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task SendAsync(byte[] data)
    {
        ArgumentOutOfRangeException.ThrowIfZero(data.Length);
        lock (_gate)
        {
            if (_closing) throw new InvalidOperationException("连接已关闭");
            if (_write.HasValue) throw new InvalidOperationException("上一条数据仍在等待发送");
            var pending = new WriteRequest(data.ToArray(), new(TaskCreationOptions.RunContinuationsAsynchronously));
            _write = pending;
            _wake.Set();
            return pending.Completion.Task;
        }
    }

    private void Run(Func<ISerialDevice> create)
    {
        WriteRequest? active = null;
        try
        {
            using var device = create();
            device.Open();
            _log.BeginSession();
            _opened.SetResult();
            var buffer = new byte[4096];
            while (true)
            {
                lock (_gate)
                {
                    if (_closing) return;
                    active = _write;
                    _write = null;
                }
                if (active is { } request)
                {
                    device.Write(request.Data);
                    _log.Append(Direction.TX, request.Data);
                    request.Completion.TrySetResult();
                    active = null;
                }
                int received = device.ReadAvailable(buffer);
                if (received > 0) _log.Append(Direction.RX, buffer.AsSpan(0, received));
                else _wake.WaitOne(12);
            }
        }
        catch (Exception ex)
        {
            Failure = ex;
            _opened.TrySetException(ex);
            active?.Completion.TrySetException(ex);
        }
        finally
        {
            lock (_gate)
            {
                _closing = true;
                _write?.Completion.TrySetCanceled();
                _write = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_closing)
            {
                _closing = true;
                _wake.Set();
            }
        }
        await _worker.ConfigureAwait(false);
        _wake.Dispose();
    }
}
