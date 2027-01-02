using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// Run the vendor's native discovery API out of process. No programming functions are imported.
internal static class CubeBridge
{
    const string Api = "CubeProgrammer_API.dll";
    [StructLayout(LayoutKind.Explicit, Size = 312)]
    struct Probe
    {
        [FieldOffset(0)] public int Port;
        [FieldOffset(76)] public int Mode;
        [FieldOffset(80)] public int Reset;
        [FieldOffset(192)] public int Frequency;
        [FieldOffset(200)] public int Shared;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool SetDllDirectory(string directory);
    [DllImport(Api)] static extern void setLoadersPath(string dir);
    [DllImport(Api)] static extern int getStLinkList(out IntPtr probes, int shared);
    [DllImport(Api)] static extern int connectStLink(Probe probe);
    [DllImport(Api)] static extern IntPtr getDeviceGeneralInf();
    [DllImport(Api)] static extern int getStorageStructure(out IntPtr result);
    [DllImport(Api)] static extern void disconnect();
    [DllImport(Api)] static extern void deleteInterfaceList();
    static string Field(IntPtr p, int offset, int length)
    {
        return Marshal.PtrToStringAnsi(IntPtr.Add(p, offset), length).Split('\0')[0].Trim().Replace('\t', ' ');
    }

    // CubeProgrammer_API.h debugConnectParameters.freq starts at offset 88.
    // Its SWD table follows the 12 JTAG rates and the JTAG count.
    static int SelectFrequency(IntPtr ptr, int limit)
    {
        int count = Marshal.ReadInt32(ptr, 188);
        if (count < 1 || count > 12) throw new Exception("调试器未返回有效 SWD 频率表，请选择自动。");
        int best = 0;
        for (int i = 0; i < count; i++)
        {
            int rate = Marshal.ReadInt32(ptr, 140 + i * 4);
            if (rate > best && rate <= limit) best = rate;
        }
        if (best == 0) throw new Exception("调试器不支持该频率或更低频率，请调高 SWD 频率上限。");
        return best;
    }

    static void Inspect(string requested, int mode, int limit)
    {
        setLoadersPath("./.");
        IntPtr list;
        int count = getStLinkList(out list, 0);
        if (count < 1 || count > 64 || list == IntPtr.Zero) throw new Exception("未找到 ST-LINK，请检查调试器和驱动。");
        try
        {
            if (count > 1 && requested == "") throw new Exception("有多个 ST-LINK，请在设置中指定调试器序列号。");
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = IntPtr.Add(list, i * Marshal.SizeOf(typeof(Probe)));
                string sn = Field(ptr, 8, 33);
                if (requested != "" && !String.Equals(sn, requested, StringComparison.OrdinalIgnoreCase)) continue;
                var p = (Probe)Marshal.PtrToStructure(ptr, typeof(Probe));
                p.Port = 1;
                p.Mode = mode;
                p.Reset = mode == 2 ? 1 : 0; // hardware reset for Under Reset
                if (limit > 0)
                {
                    p.Frequency = SelectFrequency(ptr, limit);
                    Console.WriteLine("SWD\t{0}", p.Frequency);
                }
                p.Shared = 0;
                if (connectStLink(p) != 0) throw new Exception(mode == 2
                    ? "Under Reset 连接失败，请检查 NRST、供电和 SWD 接线，或降低频率。"
                    : "ST-LINK 连接失败，请检查供电和 SWD 接线，或降低频率。");
                try
                {
                    IntPtr info = getDeviceGeneralInf(), map;
                    if (info == IntPtr.Zero || getStorageStructure(out map) != 0 || map == IntPtr.Zero)
                        throw new Exception("芯片没有返回 Flash 布局。");
                    int n = Marshal.ReadInt32(map);
                    var banks = Marshal.ReadIntPtr(map, 8);
                    if (n < 1 || n > 32 || banks == IntPtr.Zero) throw new Exception("无法读取 Flash Bank。");
                    Console.WriteLine("CHIP\t{0}\t{1}\t{2}\t{3}", sn, Marshal.ReadInt16(info) & 65535, Field(info, 36, 100), Marshal.ReadInt32(info, 4));
                    for (int b = 0; b < n; b++)
                    {
                        int size = Marshal.ReadInt32(banks, b * 16);
                        var sectors = Marshal.ReadIntPtr(banks, b * 16 + 8);
                        if (size < 1 || size > 131072 || sectors == IntPtr.Zero) throw new Exception("无效的扇区表。");
                        for (int k = 0; k < size; k++)
                            Console.WriteLine("PAGE\t{0}\t{1}\t{2}", Marshal.ReadInt32(sectors, k * 12),
                                Marshal.ReadInt32(sectors, k * 12 + 8), Marshal.ReadInt32(sectors, k * 12 + 4));
                    }
                    return;
                }
                finally { disconnect(); }
            }
            throw new Exception("未找到指定的 ST-LINK。");
        }
        finally { deleteInterfaceList(); }
    }
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length != 3 || !File.Exists(Api) || !SetDllDirectory(Environment.CurrentDirectory))
                throw new Exception("请检查 CubeProgrammer x64 安装目录。");
            int mode = args[1] == "NORMAL" ? 0 : args[1] == "HOTPLUG" ? 1 : args[1] == "UR" ? 2 : -1;
            int limit;
            if (mode < 0 || !int.TryParse(args[2], out limit) || limit < 0 || limit > 24000)
                throw new Exception("无效的 ST-LINK 连接参数。");
            Inspect(args[0], mode, limit);
            return 0;
        }
        catch (Exception e) { Console.WriteLine("ERROR\t" + e.Message); return 1; }
    }
}
