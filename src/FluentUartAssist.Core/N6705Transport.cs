using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentUartAssist.Core;

// Blocking I/O lives on a worker. Never retry a command after a transport failure,
// particularly OUTP ON. A timeout can leave a partial response on either bus.
internal abstract class N6705Transport : IDisposable
{
    protected abstract void Send(byte[] data);
    protected abstract int Receive(byte[] data, out bool endOfMessage);
    public abstract void Dispose();

    public void Write(string command) => Send(Encoding.ASCII.GetBytes(command + "\n"));

    public string Query(string command) => Encoding.ASCII.GetString(Request(command, false)).Trim();

    public byte[] Block(string command) => Request(command, true);

    private readonly byte[] _buffer = new byte[32768];
    private byte[] Request(string command, bool binary)
    {
        Write(command);
        using var message = new MemoryStream();
        int header = 0, length = -1;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            int read = Receive(_buffer, out bool end);
            if (read <= 0) throw new EndOfStreamException("6705 连接已中断。");
            message.Write(_buffer, 0, read);
            var data = message.GetBuffer().AsSpan(0, (int)message.Length);
            if (data.Length > 65536) throw new InvalidDataException("6705 响应过长。");
            if (!binary)
            {
                if (end || data[^1] == '\n') return data.ToArray();
            }
            else
            {
                // IEEE 488.2 definite-length blocks. LF may be part of a float.
                if (data[0] != '#') throw new InvalidDataException("未收到 ELOG 二进制数据块。");
                if (length < 0 && data.Length >= 2)
                {
                    header = 2 + data[1] - '0';
                    if (header is < 3 or > 11) throw new InvalidDataException("ELOG 数据头无效。");
                    if (data.Length >= header && (!int.TryParse(data[2..header], NumberStyles.None,
                        CultureInfo.InvariantCulture, out length) || length > 65500))
                        throw new InvalidDataException("ELOG 数据长度无效。");
                }
                if (length >= 0 && data.Length >= header + length)
                {
                    var tail = data[(header + length)..];
                    if (tail.SequenceEqual("\n"u8) || tail.SequenceEqual("\r\n"u8) || end && tail.IsEmpty)
                        return data.Slice(header, length).ToArray();
                    if (tail.Length > 1 || tail.Length == 1 && tail[0] != '\r')
                        throw new InvalidDataException("ELOG 数据尾无效。");
                }
                if (end) throw new InvalidDataException("ELOG 数据块不完整。");
            }
        } while (clock.Elapsed < TimeSpan.FromSeconds(5));
        throw new IOException("6705 接收超时。");
    }
}

internal sealed class N6705Socket : N6705Transport
{
    private readonly TcpClient _client = new() { NoDelay = true, SendTimeout = 3500, ReceiveTimeout = 3500 };
    public N6705Socket(string host, int port)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _client.ConnectAsync(host.Trim(), port, timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { Dispose(); throw new IOException("连接超时，请检查主机地址与 TCP 5025 端口。"); }
        catch { Dispose(); throw; }
    }
    protected override void Send(byte[] data) => _client.GetStream().Write(data);
    protected override int Receive(byte[] data, out bool endOfMessage)
    {
        endOfMessage = false;
        return _client.GetStream().Read(data);
    }
    public override void Dispose() => _client.Dispose();
}

internal sealed class N6705Visa : N6705Transport
{
    private const string Library = "visa64.dll";
    private const int NotFound = unchecked((int)0xBFFF0011);
    private const int MaxCount = 0x3FFF0006;
    private uint _manager, _session;

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viOpenDefaultRM(out uint manager);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viFindRsrc(uint manager, string pattern, out uint list, out uint count, StringBuilder resource);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viFindNext(uint list, StringBuilder resource);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viOpen(uint manager, string resource, uint mode, uint timeout, out uint session);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viSetAttribute(uint session, uint attribute, nuint value);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viWrite(uint session, byte[] buffer, uint count, out uint written);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viRead(uint session, [Out] byte[] buffer, uint count, out uint read);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int viClose(uint handle);

    private static void Check(int status)
    {
        if (status < 0) throw new IOException($"USB VISA 通信失败 (0x{status:X8})，请检查连接、驱动和仪器占用。");
    }
    private static uint Manager()
    {
        try { Check(viOpenDefaultRM(out uint rm)); return rm; }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new IOException("请安装 Keysight IO Libraries Suite 的 64 位 VISA 和 USBTMC 驱动，或使用网口。", ex);
        }
    }

    public static string[] Find()
    {
        uint manager = Manager(), list = 0;
        try
        {
            var name = new StringBuilder(512);
            int status = viFindRsrc(manager, "USB?*::INSTR", out list, out uint count, name);
            if (status == NotFound) return [];
            Check(status);
            var resources = new List<string>();
            for (int i = 0; i < count; i++)
            {
                if (i > 0) Check(viFindNext(list, name.Clear()));
                resources.Add(name.ToString());
            }
            return resources.ToArray();
        }
        finally { if (list != 0) viClose(list); viClose(manager); }
    }

    public N6705Visa(string resource)
    {
        if (!resource.StartsWith("USB", StringComparison.OrdinalIgnoreCase) ||
            !resource.EndsWith("::INSTR", StringComparison.OrdinalIgnoreCase) || resource.Contains('\0'))
            throw new ArgumentException("请选择 USB VISA 仪器。");
        _manager = Manager();
        try
        {
            Check(viOpen(_manager, resource, 0, 3500, out _session));
            Check(viSetAttribute(_session, 0x3FFF001A, 3500)); // VI_ATTR_TMO_VALUE
            Check(viSetAttribute(_session, 0x3FFF0038, 0)); // VI_ATTR_TERMCHAR_EN, use USBTMC EOM
        }
        catch { Dispose(); throw; }
    }
    protected override void Send(byte[] data)
    {
        Check(viWrite(_session, data, (uint)data.Length, out uint written));
        if (written != data.Length) throw new IOException("VISA 写入不完整。");
    }
    protected override int Receive(byte[] data, out bool endOfMessage)
    {
        int result = viRead(_session, data, (uint)data.Length, out uint read);
        Check(result);
        endOfMessage = result != MaxCount;
        return checked((int)read);
    }
    public override void Dispose()
    {
        if (_session != 0) viClose(_session);
        if (_manager != 0) viClose(_manager);
        _manager = _session = 0;
    }
}
