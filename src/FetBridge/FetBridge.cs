// Private stdin/stdout pipe to the x64 application. Built with the inbox x86 .NET
// Framework compiler so the 32-bit TI driver does not require a second .NET 10 install.
using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

internal static class FetBridge
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr LoadLibraryEx(string name, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet=CharSet.Ansi, ExactSpelling=true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    // MSPDebugStack V3 public API (WINAPI).
    private delegate int Init(string name, out int version);
    private delegate int Number(out int n);
    private delegate int Probe(int index, out IntPtr name, out int busy);
    private delegate int One(int a);
    private delegate int Pair(int a, int b);
    private delegate int Triple(int a, int b, int c);
    private delegate int Open(string device, string key, int size, int code, int id);
    private delegate int Buffer([Out] byte[] data, int size);
    private delegate int Transfer(int addr, [In,Out] byte[] buf, int size, int read);
    private delegate int Voltage(out int level, out int status);
    private delegate int LastError();
    private delegate IntPtr Reason(int error);
    static IntPtr handle;
    static int start, end, sector;
    static bool fram;
    static T Api<T>(string name) where T:class
    {
        var proc = GetProcAddress(handle, "MSP430_" + name);
        if (proc == IntPtr.Zero) throw new MissingMethodException("驱动缺少 MSP430_" + name);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(proc, typeof(T));
    }
    static void Check(int status, string op)
    {
        if (status == 0) return;
        int code = Api<LastError>("Error_Number")();
        throw new IOException(op + "失败 · TI " + code + " " + Marshal.PtrToStringAnsi(Api<Reason>("Error_String")(code)));
    }
    static void Reply(string value)
    {
        Console.WriteLine("OK " + value);
        Console.Out.Flush();
    }
    static string ProbeName(string requested)
    {
        int total;
        Check(Api<Number>("GetNumberOfUsbIfs")(out total), "枚举 FET");
        string selected = null;
        for (int i=0; i<total; i++)
        {
            IntPtr ptr;
            int busy;
            Check(Api<Probe>("GetNameOfUsbIf")(i, out ptr, out busy), "获取端口");
            string port = Marshal.PtrToStringAnsi(ptr);
            if (requested == null)
            {
                Console.WriteLine((busy == 0 ? "FREE " : "BUSY ") + port);
                continue;
            }
            Console.WriteLine("LOG " + port + (busy == 0 ? " · 可用" : " · 已占用"));
            if (busy != 0 || (requested != "" && !requested.Equals(port, StringComparison.OrdinalIgnoreCase))) continue;
            if (selected != null) throw new IOException("有多个 FET，请指定端口。");
            selected = port;
        }
        if (requested == null) return null;
        if (String.IsNullOrEmpty(selected)) throw new IOException("没有匹配的空闲 FET，请检查 USB 和端口。");
        return selected;
    }
    static void Connect(string port, int protocol, int supply, int speed)
    {
        int version, mv, status;
        Check(Api<Init>("Initialize")(port, out version), "初始化");
        if (version <= 0) throw new IOException("FET 与驱动版本不匹配或在维护模式 " + version + "，请更换驱动。");
        if (supply != 0 && supply != 3300) throw new ArgumentException("供电设置无效。");
        Check(Api<One>("VCC")(0), "关闭调试器供电");
        Check(Api<Voltage>("GetExtVoltage")(out mv, out status), "检测外部电压");
        if (supply == 0)
        {
            if (mv < 1800 || mv > 3600) throw new IOException("请检查板上供电，检测到 " + mv + " mV。");
        }
        else
        {
            if (mv < 0 || mv > 300) throw new IOException("检测到外部电压 " + mv + " mV，已阻止双重供电。");
            Check(Api<One>("VCC")(supply), "设置 FET 供电");
            mv = supply;
        }
        var config = Api<Pair>("Configure");
        Check(config(8, protocol), "设置接口");
        if (speed >= 0) Check(config(15, speed), "设置速度");
        Check(Api<Open>("OpenDevice")("DEVICE_UNKNOWN", "", 0, 0, 0), "识别");
        byte[] info = new byte[512];
        Check(Api<Buffer>("GetFoundDevice")(info, info.Length), "读取器件信息");
        string name = Encoding.ASCII.GetString(info, 4, 32).Split('\0')[0].Trim();
        start = BitConverter.ToUInt16(info,36);
        end = checked(BitConverter.ToInt32(info,66)+1);
        fram = BitConverter.ToUInt16(info,106) != 0;
        sector = BitConverter.ToUInt16(info,108);
        if (BitConverter.ToUInt16(info,0) != 0xaa55 || !name.StartsWith("MSP430") ||
            start < 0x200 || end > 0x100000 || end <= start || (start|end)%2 != 0)
            throw new InvalidDataException("无效的主存储区或非 MSP430 目标。");
        Reply(String.Join("|", name, start, end, sector, fram ? 1 : 0, port, mv));
    }
    static void Session()
    {
        var memory = Api<Transfer>("Memory");
        var erase = Api<Triple>("Erase");
        for (string line; (line=Console.ReadLine()) != null;)
        {
            if (line=="close") break;
            if (line=="reset")
            {
                Check(Api<Triple>("Reset")(2,1,1), "复位");
                Reply("reset");
                break;
            }
            var fields = line.Split(' ');
            int a = Int32.Parse(fields[1]), n = Int32.Parse(fields[2]);
            if (fields[0] == "main")
            {
                if (fram || a != start || n != end - start) throw new IOException("主存储区不匹配。");
                Check(erase(1, start, end - start), "主区擦除");
                Reply("main");
                continue;
            }
            if (n < 1 || n > 65536 || a < start || a > end-n || ((a|n)&1)!=0)
                throw new IOException("操作超出主存储区或未对齐。");
            switch(fields[0])
            {
                case "erase":
                    if (fram || sector <= 0 || (a-start)%sector != 0 || n!=Math.Min(sector,end-a))
                        throw new IOException("擦除范围不匹配。");
                    Check(erase(0,a,n),"扇区擦除");
                    Reply("erase");
                    break;
                case "read":
                    byte[] b = new byte[n];
                    Check(memory(a,b,n,1),"读回");
                    Reply(Convert.ToBase64String(b));
                    break;
                case "write":
                    byte[] w = Convert.FromBase64String(fields[3]);
                    if (w.Length!=n) throw new IOException("写入长度无效。");
                    Check(memory(a,w,n,0),"写入");
                    Reply("write");
                    break;
                default: throw new IOException("未知请求。");
            }
        }
    }
    static int Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (IntPtr.Size != 4 || args.Length < 2 || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
            string path = Path.GetFullPath(args[0]);
            handle = LoadLibraryEx(path, IntPtr.Zero, 0x1100); // DLL directory + default safe directories
            if (handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            Api<Init>("Initialize"); Api<One>("VCC"); Api<Pair>("Configure"); Api<Open>("OpenDevice");
            Api<Number>("GetNumberOfUsbIfs"); Api<Probe>("GetNameOfUsbIf"); Api<Buffer>("GetFoundDevice");
            Api<Triple>("Erase"); Api<Transfer>("Memory"); Api<Triple>("Reset"); Api<Voltage>("GetExtVoltage");
            Api<LastError>("Error_Number"); Api<Reason>("Error_String");
            var close = Api<One>("Close");
            if (args[1]=="check") { Reply("MSPDebugStack x86"); return 0; }
            if (args[1]=="ports") { ProbeName(null); return 0; }
            if (args[1]!="connect" || args.Length!=6) return 2;
            string port = ProbeName(args[2]);
            try { Connect(port,Int32.Parse(args[3]),Int32.Parse(args[4]),Int32.Parse(args[5])); Session(); }
            finally { Check(close(0),"关闭 FET"); }
            Reply("closed");
            return 0;
        }
        catch(Exception ex) { Console.WriteLine("ERR "+ex.Message.Replace('\n',' ').Replace('\r',' ')); return 1; }
    }
}
