using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FluentUartAssist.Core;

/// <summary>Exclusive CMSIS-DAP v2 session for one LY-Link. Opening only queries the probe itself.</summary>
public sealed class LyLinkDapUsb : IDisposable
{
    private const int MaximumPacket = 512;
    private readonly IPipes _pipes;
    private readonly int _timeoutMs;
    private readonly object _gate = new();
    private bool _disposed;

    public string Serial { get; }
    public string Product { get; }
    public string Firmware { get; }
    public int PacketSize { get; } = MaximumPacket;

    [SupportedOSPlatform("windows")]
    public static LyLinkDapUsb Open(string serial, int timeoutMs = 1000) =>
        Connect(serial, timeoutMs, parent => new WinUsbPipes(FindPath(parent)));

    internal interface IPipes : IDisposable
    {
        int Write(byte[] request, int timeoutMs);
        int Read(byte[] buffer, int timeoutMs);
    }

    internal static LyLinkDapUsb Connect(string serial, int timeoutMs, Func<string, IPipes> open)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, 1);
        if (string.IsNullOrEmpty(serial) || serial.Length > 126 ||
            serial.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("请选择具有有效 USB 序列号的 LY-Link。", nameof(serial));
        var pipes = open(UsbId + @"\" + serial);
        try { return new LyLinkDapUsb(pipes, serial, timeoutMs); }
        catch { pipes.Dispose(); throw; }
    }

    private LyLinkDapUsb(IPipes pipes, string serial, int timeoutMs)
    {
        _pipes = pipes;
        _timeoutMs = timeoutMs;
        Serial = TextInfo(3);
        if (!Serial.Equals(serial, StringComparison.OrdinalIgnoreCase))
            throw new IOException("CMSIS-DAP 序列号与所选 LY-Link 不符，请重新选择设备。");
        Product = TextInfo(2);
        if (Product is not ("CMSIS-DAP" or "CMSIS-DAP v2"))
            throw new IOException("所选接口未返回 LY-Link 的 CMSIS-DAP 产品标识。");
        var size = Info(0xff);
        if (size.Length != 2 || BinaryPrimitives.ReadUInt16LittleEndian(size) is < 64 or > MaximumPacket)
            throw new InvalidDataException("CMSIS-DAP 数据包大小无效。");
        PacketSize = BinaryPrimitives.ReadUInt16LittleEndian(size);
        Firmware = TextInfo(9); // Optional. DAP_Info 04 is the protocol version, not the firmware.
    }

    private byte[] Info(byte field)
    {
        var reply = Transfer([0, field]);
        if (reply.Length < 2 || reply[1] > reply.Length - 2)
            throw new InvalidDataException("CMSIS-DAP 信息回复不完整。");
        return reply[2..(2 + reply[1])];
    }

    private string TextInfo(byte field)
    {
        string text = Encoding.UTF8.GetString(Info(field)).TrimEnd('\0');
        if (text.Any(char.IsControl)) throw new InvalidDataException("CMSIS-DAP 返回的文本无效。");
        return text;
    }

    public byte[] Exchange(byte[] request)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(request);
            if (request.Length == 0 || request.Length > PacketSize) throw new ArgumentOutOfRangeException(nameof(request));
            try { return Transfer(request); }
            // A late or mismatched reply cannot safely be associated with a later command.
            catch { Dispose(); throw; }
        }
    }

    private byte[] Transfer(byte[] request)
    {
        long start = Stopwatch.GetTimestamp();
        if (_pipes.Write(request, _timeoutMs) != request.Length)
            throw new IOException("CMSIS-DAP 请求未完整发送。");
        int remaining = _timeoutMs - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (remaining < 1) throw new TimeoutException("CMSIS-DAP 请求超时。");
        var buffer = new byte[PacketSize];
        int read = _pipes.Read(buffer, remaining);
        if (read < 1 || read > buffer.Length || buffer[0] != request[0])
            throw new InvalidDataException("CMSIS-DAP 回复长度或命令标识异常。");
        return read == buffer.Length ? buffer : buffer[..read];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pipes.Dispose();
        }
    }

    private const string UsbId = @"USB\VID_CAFE&PID_4011";
    private const string DapId = UsbId + @"&MI_00\";
    private const string Cfg = "cfgmgr32.dll";
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport(Cfg)] private static extern uint CM_Get_Child(out uint child, uint parent, uint flags);
    [DllImport(Cfg)] private static extern uint CM_Get_Sibling(out uint sibling, uint node, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, int length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, [Out] byte[] bytes, ref uint length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid id, string instance, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_Interface_ListW(ref Guid id, string instance, [Out] char[] names, uint length, uint flags);

    private static string Property(uint node, string format, uint id)
    {
        var key = new PropertyKey { Format = new Guid(format), Id = id };
        var bytes = new byte[512];
        uint length = (uint)bytes.Length;
        return CM_Get_DevNode_PropertyW(node, ref key, out uint type, bytes, ref length, 0) == 0 && type == 0x12
            ? Encoding.Unicode.GetString(bytes, 0, (int)length).TrimEnd('\0') : "";
    }

    internal static bool IsDapInterface(string instance, string service, string busName) =>
        instance.StartsWith(DapId, StringComparison.OrdinalIgnoreCase) && instance.Length > DapId.Length &&
        service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase) &&
        busName.Equals("CMSIS-DAP v2", StringComparison.OrdinalIgnoreCase);

    // Resolve only the selected physical parent's MI_00. Pass that child to both CM list calls;
    // enumerating the class globally and picking its first path could open someone else's probe.
    private static string FindPath(string parentId)
    {
        if (CM_Locate_DevNodeW(out uint parent, parentId, 0) != 0 || CM_Get_Child(out uint child, parent, 0) != 0)
            throw new IOException("所选 LY-Link 已断开或未识别，请刷新设备列表。");
        var name = new StringBuilder(256);
        string? instance = null;
        do
        {
            if (CM_Get_Device_IDW(child, name.Clear(), name.Capacity, 0) != 0) continue;
            string id = name.ToString();
            if (!id.StartsWith(DapId, StringComparison.OrdinalIgnoreCase)) continue;
            string service = Property(child, "A45C254E-DF1C-4EFD-8020-67D146A850E0", 6);
            string busName = Property(child, "540B947E-8B40-45BC-A8A2-6A0B894CBDA2", 4);
            if (!IsDapInterface(id, service, busName)) continue;
            if (instance != null) throw new IOException("LY-Link 调试接口不唯一，请重新选择设备。");
            instance = id;
        } while (CM_Get_Sibling(out child, child, 0) == 0);

        if (instance != null)
        {
            var guid = new Guid("CDB3B5AD-293B-4663-AA36-1AAE46463776");
            for (int retry = 0; retry < 3; retry++)
            {
                if (CM_Get_Device_Interface_List_SizeW(out uint size, ref guid, instance, 0) != 0 || size is < 2 or > 65536) break;
                var paths = new char[size];
                uint result = CM_Get_Device_Interface_ListW(ref guid, instance, paths, size, 0);
                if (result == 0x1a) continue; // CR_BUFFER_SMALL
                if (result == 0 && new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries) is [var path])
                    return path;
                break;
            }
        }
        throw new IOException("未找到所选 LY-Link 的唯一 CMSIS-DAP v2 接口，请检查 WinUSB 驱动与设备连接。");
    }

    private sealed class WinUsbPipes : IPipes
    {
        private const string Usb = "winusb.dll";
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Descriptor { public byte Length, Type, Number, Alternate, Endpoints, Class, Subclass, Protocol, Name; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Pipe { public int Type; public byte Id; public ushort Size; public byte Interval; }
        private sealed class InterfaceHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public InterfaceHandle() : base(true) { }
            protected override bool ReleaseHandle() => WinUsb_Free(handle);
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint attributes, uint creation, uint flags, nint template);
        [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_Initialize(SafeFileHandle file, out InterfaceHandle device);
        [DllImport(Usb)] private static extern bool WinUsb_Free(nint device);
        [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_QueryInterfaceSettings(InterfaceHandle device, byte alternate, out Descriptor descriptor);
        [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_QueryPipe(InterfaceHandle device, byte alternate, byte index, out Pipe pipe);
        [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_SetPipePolicy(InterfaceHandle device, byte ep, uint policy, int size, ref int value);
        [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_WritePipe(InterfaceHandle device, byte ep, byte[] data, int length, out int done, nint overlapped);
        [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_ReadPipe(InterfaceHandle device, byte ep, [Out] byte[] data, int length, out int done, nint overlapped);

        private readonly SafeFileHandle _file;
        private readonly InterfaceHandle _device;
        private readonly byte _out, _in;

        public WinUsbPipes(string path)
        {
            _file = CreateFileW(path, 0xc0000000, 0, 0, 3, 0x40000000, 0);
            try
            {
                if (_file.IsInvalid || !WinUsb_Initialize(_file, out _device))
                    throw Error("无法打开 LY-Link 调试接口");
                if (!WinUsb_QueryInterfaceSettings(_device, 0, out var descriptor))
                    throw Error("无法读取 LY-Link 接口描述");
                if (descriptor is not { Type: 4, Number: 0, Alternate: 0, Endpoints: 2 or 3, Class: 0xff, Subclass: 0, Protocol: 0 })
                    throw new IOException("LY-Link 的 USB 接口与 CMSIS-DAP v2 不匹配。");
                // CMSIS-DAP v2 defines command OUT, response IN, then optional SWO IN.
                if (!WinUsb_QueryPipe(_device, 0, 0, out var output) || !WinUsb_QueryPipe(_device, 0, 1, out var input))
                    throw Error("无法读取 CMSIS-DAP 端点");
                if (output.Type != 2 || input.Type != 2 || output.Id is < 1 or > 15 || input.Id is < 0x81 or > 0x8f)
                    throw new IOException("CMSIS-DAP 批量端点不匹配。");
                _out = output.Id;
                _in = input.Id;
            }
            catch { Dispose(); throw; }
        }

        public int Write(byte[] request, int timeoutMs)
        {
            if (!WinUsb_SetPipePolicy(_device, _out, 3, sizeof(int), ref timeoutMs) ||
                !WinUsb_WritePipe(_device, _out, request, request.Length, out int done, 0))
                throw Error("CMSIS-DAP 发送失败");
            return done;
        }

        public int Read(byte[] buffer, int timeoutMs)
        {
            if (!WinUsb_SetPipePolicy(_device, _in, 3, sizeof(int), ref timeoutMs) ||
                !WinUsb_ReadPipe(_device, _in, buffer, buffer.Length, out int done, 0))
                throw Error("CMSIS-DAP 读取失败");
            return done;
        }

        private static Exception Error(string action)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            return error.NativeErrorCode switch
            {
                121 or 1460 => new TimeoutException("CMSIS-DAP 通信超时。", error),
                5 or 32 or 170 => new IOException("LY-Link 调试接口被占用或访问受限，请退出占用它的调试器后重试。", error),
                _ => new IOException($"{action}。{error.Message}", error)
            };
        }

        public void Dispose()
        {
            _device?.Dispose();
            _file.Dispose();
        }
    }
}
