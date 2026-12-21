using System.IO.Ports;

namespace FluentUartAssist.Core;

public sealed record PortOptions(string PortName, int BaudRate = 115200, int DataBits = 8,
    Parity Parity = Parity.None, StopBits StopBits = StopBits.One, Handshake Handshake = Handshake.None)
{
    public const string Local = "本地回环";
    public bool ManualRts => Handshake is not (Handshake.RequestToSend or Handshake.RequestToSendXOnXOff);
    public bool IsLocal => PortName == Local;
    public string Summary => $"{DataBits}-{Parity.ToString()[0]}-{(StopBits == StopBits.OnePointFive ? "1.5" : ((int)StopBits).ToString())}";
    public static string[] Available() => [.. SerialPort.GetPortNames()
        .Where(n => n.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(n.AsSpan(3), out _))
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];
}

public sealed record LineState(bool Dtr, bool Rts, bool? Cts, bool? Dsr);
internal interface ISerialDevice : IDisposable
{
    void Open();
    int ReadAvailable(byte[] bytes);
    void Write(byte[] bytes);
    void SetLine(bool dtr, bool enabled) => throw new NotSupportedException();
    LineState? ReadLines() => null;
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
    public void SetLine(bool dtr, bool enabled)
    {
        if (dtr) _port.DtrEnable = enabled;
        else _port.RtsEnable = enabled;
    }
    public LineState ReadLines() => new(_port.DtrEnable,
        _port.Handshake is Handshake.None or Handshake.XOnXOff && _port.RtsEnable, _port.CtsHolding, _port.DsrHolding);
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
public sealed class SerialSession : IAsyncDisposable, IPacketSender
{
    private readonly record struct WriteRequest(byte[] Data, TaskCompletionSource Completion, CancellationToken Token);
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TrafficLog _log;
    private readonly Task _worker;
    private WriteRequest? _write;
    private bool _closing;
    private (bool Dtr, bool Enabled, TaskCompletionSource Done)? _line;
    private volatile LineState? _lines;
    public LineState? Lines => _lines;

    public Task ChangeLineAsync(bool dtr, bool enabled)
    {
        lock (_gate)
        {
            if (_closing || _lines is null) throw new InvalidOperationException("当前设备不支持控制线");
            if (!dtr && !Options.ManualRts) throw new InvalidOperationException("硬件流控已接管 RTS");
            if (_line != null) throw new InvalidOperationException("正在设置控制线");
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _line = (dtr, enabled, done);
            _wake.Set();
            return done.Task;
        }
    }

    private void UpdateLines(ISerialDevice device)
    {
        try { _lines = device.ReadLines(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            _lines = null;
        }
    }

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

    private readonly SemaphoreSlim _writer = new(1, 1);

    public async Task SendAsync(byte[] data, CancellationToken token = default)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try { await QueueWrite(data, token).ConfigureAwait(false); }
        finally { _writer.Release(); }
    }

    private Task QueueWrite(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfZero(data.Length);
        lock (_gate)
        {
            if (_closing) throw new InvalidOperationException("连接已关闭");
            if (_write.HasValue) throw new InvalidOperationException("上一条数据仍在等待发送");
            var pending = new WriteRequest(data.ToArray(), new(TaskCreationOptions.RunContinuationsAsynchronously), token);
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
            UpdateLines(device);
            long poll = Environment.TickCount64;
            _opened.SetResult();
            var buffer = new byte[4096];
            while (true)
            {
                (bool Dtr, bool Enabled, TaskCompletionSource Done)? line;
                lock (_gate)
                {
                    if (_closing) return;
                    line = _line;
                    _line = null;
                    active = _write;
                    _write = null;
                }
                if (line is { } control)
                {
                    try
                    {
                        device.SetLine(control.Dtr, control.Enabled);
                        UpdateLines(device);
                        control.Done.TrySetResult();
                    }
                    catch (Exception ex) { control.Done.TrySetException(ex); }
                }
                if (Environment.TickCount64 >= poll)
                {
                    poll = Environment.TickCount64 + 250;
                    UpdateLines(device);
                }
                if (active is { } request)
                {
                    if (request.Token.IsCancellationRequested)
                    {
                        request.Completion.TrySetCanceled(request.Token);
                        active = null;
                        continue;
                    }
                    device.Write(request.Data);
                    _log.Append(Direction.TX, request.Data);
                    request.Completion.TrySetResult();
                    active = null;
                }
                int received = device.ReadAvailable(buffer);
                if (received > 0) _log.Append(Direction.RX, buffer.AsSpan(0, received));
                else _wake.WaitOne(4);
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
                _line?.Done.TrySetCanceled();
                _line = null;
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
