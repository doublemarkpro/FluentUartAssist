using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record LyLinkDevice(string Path, string Serial, string? Port);

// One request and its reply. Windows includes the report ID even on unnumbered HID collections.
internal sealed class LyLinkFrames
{
    internal const int ReportLength = 65;
    private const int MaxPacket = 512;
    private readonly byte _sequence;
    private readonly byte[] _tag;
    private readonly int _header;
    private byte[]? _reply;
    private int _received, _index;

    internal LyLinkFrames(byte sequence, byte[] tag)
    {
        if (sequence == 0 || tag.Length is not (0 or 8)) throw new ArgumentException("LY-Link 报告标识无效。");
        _sequence = sequence;
        _tag = tag;
        _header = 5 + tag.Length;
    }

    internal IEnumerable<byte[]> Encode(byte[] request)
    {
        if (request.Length is < 1 or > MaxPacket) throw new ArgumentOutOfRangeException(nameof(request));
        int stride = ReportLength - _header;
        ushort length = (ushort)(request.Length | (_tag.Length == 0 ? 0 : 0x8000));
        for (int offset = 0; offset < request.Length; offset += stride)
        {
            var report = new byte[ReportLength];
            report[1] = _sequence;
            report[2] = (byte)(offset / stride);
            BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(3), length);
            _tag.CopyTo(report, 5);
            request.AsSpan(offset, Math.Min(stride, request.Length - offset)).CopyTo(report.AsSpan(_header));
            yield return report;
        }
    }

    internal byte[]? Accept(ReadOnlySpan<byte> report)
    {
        if (report.Length < 5 || report.Length > ReportLength) throw new InvalidDataException("LY-Link HID 报告长度异常。");
        int field = BinaryPrimitives.ReadUInt16LittleEndian(report[3..]);
        // Several readers can receive the same broadcast. Never combine fragments from different requests.
        if (report[0] != 0 || report[1] != _sequence || (field >= 0x8000) != (_tag.Length != 0)) return null;
        if (report.Length < _header) throw new InvalidDataException("LY-Link HID 报告头不完整。");
        if (!report[5.._header].SequenceEqual(_tag)) return null;
        int length = field & 0x7fff;
        if (length is < 1 or > MaxPacket || report[2] != _index ||
            _reply != null && (length != _reply.Length || _received == length))
            throw new InvalidDataException("LY-Link HID 数据分片丢失或乱序。");
        _reply ??= new byte[length];
        int count = Math.Min(length - _received, ReportLength - _header);
        if (report.Length < _header + count) throw new InvalidDataException("LY-Link HID 数据分片不完整。");
        report.Slice(_header, count).CopyTo(_reply.AsSpan(_received));
        _index++;
        _received += count;
        return _received == length ? _reply : null;
    }
}

/// <summary>Shared LY-Link Control HID. Scanning and opening never claim the CDC or CMSIS-DAP bulk interface.</summary>
[SupportedOSPlatform("windows")]
public sealed class LyLinkHid : IDisposable
{
    private const string UsbId = @"USB\VID_CAFE&PID_4011";
    private const string HidPrefix = @"\\?\HID#VID_CAFE&PID_4011&";
    private const string Cfg = "cfgmgr32.dll", Hid = "hid.dll";
    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes { public int Size; public ushort Vendor, Product, Version; }
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Caps { public ushort Usage, Page, Input, Output; }

    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid id, string? instance, int flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_Interface_ListW(ref Guid id, string? instance, [Out] char[] buffer, uint size, int flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport(Cfg)] private static extern uint CM_Get_Child(out uint child, uint parent, uint flags);
    [DllImport(Cfg)] private static extern uint CM_Get_Sibling(out uint sibling, uint node, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, int length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint attributes, uint creation, uint flags, nint template);
    [DllImport(Hid)] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport(Hid)] private static extern byte HidD_GetAttributes(SafeFileHandle file, ref Attributes attributes);
    [DllImport(Hid)] private static extern byte HidD_GetSerialNumberString(SafeFileHandle file, [Out] byte[] buffer, int bytes);
    [DllImport(Hid)] private static extern byte HidD_GetPreparsedData(SafeFileHandle file, out nint data);
    [DllImport(Hid)] private static extern byte HidD_FreePreparsedData(nint data);
    [DllImport(Hid)] private static extern int HidP_GetCaps(nint data, out Caps caps);
    [DllImport(Hid)] private static extern byte HidD_FlushQueue(SafeFileHandle file);

    private static string[] Paths()
    {
        HidD_GetHidGuid(out var hid);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint size, ref hid, null, 0) != 0 || size > 4_000_000) break;
            var buffer = new char[size];
            if (CM_Get_Device_Interface_ListW(ref hid, null, buffer, size, 0) == 0)
                return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Where(p => p.StartsWith(HidPrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        throw new IOException("无法枚举 Windows HID 设备。");
    }

    // Only use the CDC port of this physically present composite device. Never guess from COM order.
    private static string? Port(string serial)
    {
        if (serial.Length == 0 || serial.Contains('\\') ||
            CM_Locate_DevNodeW(out uint parent, UsbId + @"\" + serial, 0) != 0 ||
            CM_Get_Child(out uint child, parent, 0) != 0) return null;
        try
        {
            var name = new StringBuilder(256);
            string? result = null;
            do
            {
                if (CM_Get_Device_IDW(child, name.Clear(), name.Capacity, 0) != 0) continue;
                var id = name.ToString();
                if (!id.StartsWith(UsbId + "&MI_", StringComparison.OrdinalIgnoreCase)) continue;
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}\Device Parameters");
                if (key?.GetValue("PortName") is not string p || !p.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || !int.TryParse(p.AsSpan(3), out int number) || number < 1) continue;
                if (result != null) return null;
                result = p;
            } while (CM_Get_Sibling(out child, child, 0) == 0);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null; // An unavailable COM mapping must not block HID monitoring.
        }
    }

    private static bool ControlInterface(SafeFileHandle file, out string serial)
    {
        serial = "";
        var info = new Attributes { Size = Marshal.SizeOf<Attributes>() };
        if (HidD_GetAttributes(file, ref info) == 0 || info.Vendor != 0xcafe || info.Product != 0x4011 ||
            HidD_GetPreparsedData(file, out var data) == 0) return false;
        try
        {
            if (HidP_GetCaps(data, out var caps) != 0x110000 || caps.Page < 0xff00 ||
                caps.Input != LyLinkFrames.ReportLength || caps.Output != LyLinkFrames.ReportLength) return false;
        }
        finally { HidD_FreePreparsedData(data); }
        var buffer = new byte[256];
        if (HidD_GetSerialNumberString(file, buffer, buffer.Length) != 0)
            serial = Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
        return true;
    }

    public static LyLinkDevice[] Scan()
    {
        var found = new List<LyLinkDevice>();
        foreach (string path in Paths())
        {
            using var file = CreateFileW(path, 0, 3, 0, 3, 0, 0);
            if (!file.IsInvalid && ControlInterface(file, out string serial))
                found.Add(new(path, serial, Port(serial)));
        }
        return found.OrderBy(d => d.Serial, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Path).ToArray();
    }

    private readonly FileStream _stream;
    private readonly object _gate = new();
    private byte _sequence = (byte)Random.Shared.Next(1, 256);
    private bool _tagged;
    private bool _disposed;
    public string Serial { get; private set; } = "";

    private LyLinkHid(SafeFileHandle file) => _stream = new(file, FileAccess.ReadWrite, bufferSize: 1, isAsync: true);

    public static LyLinkHid Open(LyLinkDevice device)
    {
        if (!Paths().Contains(device.Path, StringComparer.OrdinalIgnoreCase))
            throw new IOException("所选 LY-Link 已拔出，请刷新设备列表。");
        var file = CreateFileW(device.Path, 0xc0000000, 3, 0, 3, 0x40000000, 0);
        LyLinkHid? probe = null;
        try
        {
            if (file.IsInvalid) throw new IOException("打开 LY-Link Control HID 失败。", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!ControlInterface(file, out string serial))
                throw new IOException("LY-Link 控制接口不匹配，请检查设备与固件。");
            probe = new LyLinkHid(file);
            var reply = probe.Exchange([0, 3, .. "LYH2"u8]);
            if (reply.Length < 3 || reply[0] != 0 || reply[1] == 0 || reply.Length < 2 + reply[1])
                throw new InvalidDataException("LY-Link 序列号应答无效。");
            probe.Serial = Encoding.ASCII.GetString(reply, 2, reply[1]).TrimEnd('\0').Trim();
            if (probe.Serial.Length == 0 ||
                serial.Length != 0 && !serial.Equals(probe.Serial, StringComparison.OrdinalIgnoreCase) ||
                device.Serial.Length != 0 && !device.Serial.Equals(probe.Serial, StringComparison.OrdinalIgnoreCase))
                throw new IOException("LY-Link 序列号与所选设备不一致，请重新选择。");
            probe._tagged = reply.AsSpan(2 + reply[1]).SequenceEqual("LYH2"u8);
            return probe;
        }
        catch
        {
            if (probe != null) probe.Dispose();
            else file.Dispose();
            throw;
        }
    }

    // A single absolute deadline covers every fragment, including other applications' replies.
    // FileStream owns the overlapped operations and drains cancellation before releasing its buffers.
    public byte[] Exchange(byte[] request, int timeoutMs = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, 1);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var deadline = new CancellationTokenSource(timeoutMs);
            var token = deadline.Token;
            var frames = new LyLinkFrames(_sequence, _tagged ? RandomNumberGenerator.GetBytes(8) : []);
            _sequence = _sequence == byte.MaxValue ? (byte)1 : (byte)(_sequence + 1);
            try
            {
                HidD_FlushQueue(_stream.SafeFileHandle);
                foreach (var packet in frames.Encode(request))
                    _stream.WriteAsync(packet.AsMemory(), token).AsTask().GetAwaiter().GetResult();
                var input = new byte[LyLinkFrames.ReportLength];
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int read = _stream.ReadAsync(input.AsMemory(), token).AsTask().GetAwaiter().GetResult();
                    if (read == 0) throw new EndOfStreamException("LY-Link 已断开。");
                    if (frames.Accept(input.AsSpan(0, read)) is { } data) return data;
                }
            }
            catch (OperationCanceledException ex) when (token.IsCancellationRequested)
            {
                throw new TimeoutException("LY-Link 控制接口响应超时。", ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stream.Dispose();
        }
    }
}
