using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FluentUartAssist.Core;

[SupportedOSPlatform("windows")]
public static class DsLogicUsb
{
    private const string Usb = "winusb.dll";
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid id, string? instance, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid id, string? instance, [Out] char[] buffer, uint length, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint sharing, nint attr, int mode, uint flags, nint template);
    [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_Initialize(SafeFileHandle file, out nint device);
    [DllImport(Usb)] private static extern bool WinUsb_Free(nint device);
    [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_ControlTransfer(nint device, ulong packet, [In, Out] byte[] data, int length, out int done, nint overlapped);
    [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_WritePipe(nint device, byte ep, byte[] data, int length, out int done, nint overlapped);
    [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_ReadPipe(nint device, byte ep, nint data, int length, nint done, nint overlapped);
    [DllImport(Usb, SetLastError = true)] private static extern bool WinUsb_GetOverlappedResult(nint device, nint overlapped, out int done, bool wait);
    [DllImport(Usb)] private static extern bool WinUsb_AbortPipe(nint device, byte ep);
    [DllImport(Usb)] private static extern bool WinUsb_FlushPipe(nint device, byte ep);
    [DllImport(Usb)] private static extern bool WinUsb_SetPipePolicy(nint device, byte ep, uint policy, int length, ref uint value);

    public static DsLogic[] Scan()
    {
        var guid = new Guid("a5dcbf10-6530-11d2-901f-00c04fb951ed");
        for (int n = 0; n < 3; n++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint size, ref guid, null, 0) != 0 || size > 4_000_000) break;
            var paths = new char[size];
            if (CM_Get_Device_Interface_ListW(ref guid, null, paths, size, 0) == 0)
                return new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Select(DsLogic.FromPath).OfType<DsLogic>().ToArray();
        }
        throw new IOException("无法枚举 USB 设备。");
    }

    private static IOException Error(string action) => new(action + " · " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
    private sealed class Transfer(nint device, int size) : IDisposable
    {
        private readonly byte[] _bytes = GC.AllocateArray<byte>(size, pinned: true);
        private readonly ManualResetEvent _ready = new(false);
        private readonly nint _operation = Marshal.AllocHGlobal(32);
        private bool _pending;
        public void Queue()
        {
            _ready.Reset();
            for (int i = 0; i < 3; i++) Marshal.WriteInt64(_operation, 8 * i, 0);
            Marshal.WriteIntPtr(_operation, 24, _ready.SafeWaitHandle.DangerousGetHandle());
            if (!WinUsb_ReadPipe(device, 0x86, Marshal.UnsafeAddrOfPinnedArrayElement(_bytes, 0), size, 0, _operation) &&
                Marshal.GetLastWin32Error() != 997) throw Error("提交 USB 读取失败");
            _pending = true;
        }
        public ReadOnlySpan<byte> Receive(CancellationToken token)
        {
            if (!_ready.WaitOne(0))
            {
                int ready = WaitHandle.WaitAny([_ready, token.WaitHandle], 5000);
                if (ready == WaitHandle.WaitTimeout) throw new IOException("USB 数据超时，已停止以避免误报连续采样。");
            }
            token.ThrowIfCancellationRequested();
            _pending = false;
            if (!WinUsb_GetOverlappedResult(device, _operation, out int n, true)) throw Error("USB 数据中断，可能丢样");
            if (n == 0) throw new IOException("USB 数据提前结束。");
            return _bytes.AsSpan(0, n);
        }
        public void Dispose()
        {
            if (_pending) WinUsb_GetOverlappedResult(device, _operation, out _, true);
            Marshal.FreeHGlobal(_operation);
            _ready.Dispose();
            GC.KeepAlive(_bytes);
        }
    }

    private sealed class Link(nint handle)
    {
        private void Control(int request, byte[] data)
        {
            ulong setup = (request == 0xb2 ? 0xc0UL : 0x40UL) | (ulong)(uint)request << 8 | (ulong)data.Length << 48;
            if (!WinUsb_ControlTransfer(handle, setup, data, data.Length, out var n, 0) || n != data.Length)
                throw Error("USB 控制传输失败");
        }
        public byte[] Read(byte code, byte length = 1)
        {
            Control(0xb1, [code, 0, 0, length]);
            Thread.Sleep(10);
            var result = new byte[length];
            Control(0xb2, result);
            return result;
        }
        public void Write(byte code, params byte[] data) => Control(0xb0, [code, 0, 0, (byte)data.Length, .. data]);
        private void Register(byte address, byte value) => Control(0xb0, [14, address, 0, 1, value]);
        private void Ready(byte mask, CancellationToken token)
        {
            var timer = Stopwatch.StartNew();
            while ((Read(2)[0] & mask) == 0)
            {
                token.ThrowIfCancellationRequested();
                if (timer.ElapsedMilliseconds > 2500) throw new IOException($"DSLogic 未就绪（{mask:X2}）。");
            }
        }
        private void Bulk(byte[] bytes, bool words)
        {
            int n = bytes.Length / (words ? 2 : 1);
            Write(10, (byte)n, (byte)(n >> 8), (byte)(n >> 16));
        }
        private void Send(byte[] bytes)
        {
            if (!WinUsb_WritePipe(handle, 2, bytes, bytes.Length, out var sent, 0) || sent != bytes.Length)
                throw Error("配置 DSLogic 失败");
            Write(6, 128);
        }
        public void Arm(string filename, LogicSampling settings, CancellationToken token)
        {
            if ((Read(2)[0] & 64) == 0)
            {
                // Only load the matching volatile FPGA image from the local, installed DSView.
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DSView", "res", filename);
                if (!File.Exists(path)) throw new IOException("需要本机 DSView 配套的 FPGA 资源，请先安装 DSView。");
                var bitstream = FirmwareFile.ReadLimited(path, 4 * 1024 * 1024);
                Write(3, 251); Write(5, 252); Write(3, 4);
                Ready(32, token);
                Write(6, 127);
                Bulk(bitstream, false);
                Send(bitstream);
                Ready(128, token);
                Write(6, 127);
                Ready(64, token);
                Write(5, 1);
                Write(7, 1);
            }
            Register(0x70, 0);
            if (Read(15, 5)[4] != 0x0e) throw new IOException("FPGA 版本与 DSView 1.3.2 不匹配，已停止。");
            Register(0x78, (byte)(settings.Threshold / 3.3 * 0.6 * 255));
            Write(9);
            Write(7, 1);
            var setup = DsLogic.StreamSetup(settings);
            Bulk(setup, true);
            Ready(8, token);
            Send(setup);
            Ready(128, token);
        }
    }

    public static void Run(DsLogic probe, LogicSampling settings, LogicSampler sampler,
        Action<LogicWindow> publish, Action<LogicSampler> tick, CancellationToken token)
    {
        settings.Validate();
        if (probe.Image == null || !Scan().Contains(probe)) throw new IOException("目标设备已拔出或此型号暂不支持采样。");
        using var file = CreateFileW(probe.Path, 0xc0000000, 0, 0, 3, 0x40000000, 0);
        if (file.IsInvalid || !WinUsb_Initialize(file, out var handle))
            throw Error("无法独占 DSLogic，请关闭占用它的 DSView 并检查 WinUSB 驱动");
        var requests = new List<Transfer>();
        var link = new Link(handle);
        bool running = false;
        try
        {
            uint timeout = 3000;
            WinUsb_SetPipePolicy(handle, 2, 3, 4, ref timeout);
            WinUsb_SetPipePolicy(handle, 0, 3, 4, ref timeout);
            token.ThrowIfCancellationRequested();
            link.Arm(probe.Image, settings, token);
            WinUsb_FlushPipe(handle, 0x86);
            int packet = 512 * (int)Math.Clamp(settings.Rate * settings.Pins.Length / 8 / 100 / 512, 1, 512);
            requests.Add(new(handle, 512));
            for (int i = 0; i < 16; i++) requests.Add(new(handle, packet));
            foreach (var r in requests) r.Queue();
            link.Write(8);
            running = true;
            var header = requests[0].Receive(token);
            if (header.Length != 512 || BitConverter.ToUInt32(header) != 0x55555555)
                throw new IOException("无效的 DSLogic 采集头，已停止。");
            long check = Environment.TickCount64;
            for (int i = 1; !sampler.Done; i = i == 16 ? 1 : i + 1)
            {
                var request = requests[i];
                sampler.Feed(request.Receive(token), publish);
                if (!sampler.Done) request.Queue();
                if (sampler.Done || Environment.TickCount64 - check >= 250)
                {
                    if ((link.Read(2)[0] & 16) != 0) throw new IOException("设备报告 FIFO 溢出，已丢样，本轮数据不连续。");
                    check = Environment.TickCount64;
                }
                tick(sampler);
            }
        }
        finally
        {
            WinUsb_AbortPipe(handle, 0x86);
            if (running) try { link.Write(9); } catch (IOException) { }
            foreach (var r in requests) r.Dispose();
            WinUsb_Free(handle);
        }
    }
}
