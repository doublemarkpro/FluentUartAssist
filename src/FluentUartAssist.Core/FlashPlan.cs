using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public enum FlashBackend { Msp430, CubeStLink, JFlash, C2000, CubeJLink }
public enum FlashOperation { Program, Verify, Identify, Read, Reset }

public sealed record FlashOptions(FlashBackend Backend, string Tool, string Config, string Probe, string Model,
    string File, string Address, string Boot, string BootAddress, int Slots, int Interface, int Millivolts, int Speed, bool Run)
{
    public MspStep? Steps { get; init; }
    public MspScope Scope { get; init; }
    public string RangeStart { get; init; } = "";
    public string RangeEnd { get; init; } = "";
    public bool SerialCheck { get; init; }
    public string Query { get; init; } = "";
    public string Match { get; init; } = "";
    public string Timeout { get; init; } = "10";
}

public sealed class FlashPlan : IDisposable
{
    private readonly List<FileStream> _locks = [];
    public List<string> Details { get; } = [];
    public List<string> Arguments { get; } = [];
    public FlashBlock[] Blocks { get; private set; } = [];
    public string Target { get; private set; } = "";
    public string Warning { get; private set; } = "";
    public static string Exe(FlashBackend backend) => backend switch
    {
        FlashBackend.Msp430 => "MSP430.dll",
        FlashBackend.C2000 => "DSLite.exe",
        FlashBackend.JFlash => "JFlash.exe",
        _ => "STM32_Programmer_CLI.exe"
    };

    // Retain read-only handles until the vendor exits. Firmware and project never need temporary copies.
    private void Hold(string file)
    {
        if (!Path.IsPathFullyQualified(file)) throw new InvalidDataException("请选择文件的完整路径。");
        _locks.Add(File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read));
    }

    public static FlashPlan Prepare(FlashOptions o, FlashOperation op, bool offline = false)
    {
        var plan = new FlashPlan();
        try { plan.Build(o, op, offline); return plan; }
        catch { plan.Dispose(); throw; }
    }

    private void Build(FlashOptions o, FlashOperation op, bool offline)
    {
        bool msp = o.Backend == FlashBackend.Msp430;
        bool program = op == FlashOperation.Program;
        bool cube = o.Backend is FlashBackend.CubeStLink or FlashBackend.CubeJLink;
        if (cube && op == FlashOperation.Verify)
            throw new InvalidOperationException("CubeProgrammer 的 -v 需要紧跟写入。");
        if (op is not (FlashOperation.Program or FlashOperation.Verify) && !msp && !(op == FlashOperation.Identify && cube))
            throw new InvalidOperationException("此操作仅适用于 MSP430。");
        string exe = Exe(o.Backend);
        if (!offline)
        {
            if (!Path.GetFileName(o.Tool).Equals(exe, StringComparison.OrdinalIgnoreCase) &&
                !(msp && Path.GetFileName(o.Tool).Equals("MSP430-TI.dll", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"请指定本机可信的 {exe}。");
            Hold(o.Tool);
        }
        Target = o.Backend.ToString();
        if (cube)
        {
            bool st = o.Backend == FlashBackend.CubeStLink;
            Target = st ? "STM32 · ST-LINK · SWD" : "STM32 · J-Link · SWD";
            Arguments.AddRange(["-c", st ? "port=SWD" : "port=JLINK"]);
            if (st && o.Probe.Length > 0)
            {
                if (!Regex.IsMatch(o.Probe, "^[0-9A-Fa-f]{1,32}$")) throw new InvalidDataException("ST-LINK 序列号应为十六进制。");
                Arguments.Add("sn=" + o.Probe);
            }
        }
        if (op is FlashOperation.Identify or FlashOperation.Read or FlashOperation.Reset) return;
        if (o.Backend == FlashBackend.C2000)
        {
            if (!o.Config.EndsWith(".ccxml", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(o.File).ToLowerInvariant() is not (".out" or ".elf"))
                throw new InvalidDataException("请选择 .ccxml 目标配置及 C28x .out / .elf 文件。");
            Hold(o.Config); Hold(o.File);
            Target = C2000Image.CheckTarget(FirmwareFile.ReadLimited(o.Config, 2 * 1048576), o.Model);
            var bytes = FirmwareFile.ReadLimited(o.File);
            var img = C2000Image.Parse(bytes, o.Model);
            Details.Add($"{Path.GetFileName(o.File)}  ·  {img.Format}  ·  {img.WordCount:N0} 字\nSHA-256  {Convert.ToHexString(SHA256.HashData(bytes))}");
            Details.Add($"{Target}  ·  扇区 {img.Sectors}  ·  {Path.GetFileName(o.Config)}");
            Warning = $"请核对 .ccxml 中的探针、芯片与板上时钟。将整扇区擦除 {img.Sectors}，这些扇区内未写入的内容会丢失。";
            Arguments.AddRange(["flash", "-c", o.Config, "-t", "180", "-e"]);
            if (program)
            {
                foreach (char c in Target == "F2806" ? "ABCD" : "ABCDEFGH")
                    Arguments.AddRange(["-s", $"FlashSector{c}={(img.Sectors.Contains(c) ? 1 : 0)}"]);
                Arguments.Add("-f");
            }
            Arguments.Add("-v");
            if (program && o.Run) Arguments.Add("-u");
            Arguments.Add(o.File);
            return;
        }

        var image = new List<FlashBlock>();
        int limit = msp ? 0x100000 : 0x09000000;
        void Include(string slot, string path, string addr)
        {
            if (path.Length == 0) throw new InvalidDataException($"请选择 {slot} 文件。");
            Hold(path);
            var file = FirmwareFile.Load(path, addr, limit);
            image.AddRange(file.Blocks);
            Details.Add($"{slot} · {Path.GetFileName(path)} · {file.Blocks.Sum(b => b.Data.Length):N0} B\nSHA-256  {file.Digest}");
            Details.AddRange(file.Blocks.Take(12).Select(b => b.ToString()));
            if (file.Blocks.Length > 12) Details.Add($"… 共 {file.Blocks.Length} 段，结束地址 0x{file.Blocks[^1].End - 1:X}");
        }
        if (msp && o.Slots is < 0 or > 2) throw new InvalidDataException("请至少勾选一个固件区。");
        if (msp && o.Slots is 1 or 2) Include("BOOT", o.Boot, o.BootAddress);
        if (!msp || o.Slots != 1) Include(msp ? "APP" : "固件", o.File, o.Address);
        Blocks = msp ? MspImage.Merge(image) : FirmwareFile.Validate(image, limit);
        if (msp)
        {
            Details.Add("实际主存储区与擦除粒度将在连接 FET 后复核。");
            return;
        }
        bool bin = o.File.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
        if (!bin && !o.File.EndsWith(".hex", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("STM32 支持 .hex 和 .bin。");
        if (Blocks[0].Address < 0x08000000) throw new InvalidDataException("仅接受 0x08000000 起的 STM32 内部 Flash。");
        if (o.Backend == FlashBackend.JFlash)
        {
            if (!o.Config.EndsWith(".jflash", StringComparison.OrdinalIgnoreCase) || o.File.Contains(','))
                throw new InvalidDataException("请选择 .jflash 工程，固件路径不能含逗号。");
            Hold(o.Config);
            var config = Encoding.UTF8.GetString(FirmwareFile.ReadLimited(o.Config, 2 * 1048576));
            var chip = Regex.Match(config, @"(?im)^\s*(?:ChipName|DeviceName|Device)\s*=[^\r\n]*?\b(STM32[A-Z0-9_\-]+)");
            if (!chip.Success) throw new InvalidDataException("工程未声明 STM32 芯片，请先用 J-Flash 保存内部 Flash 工程。");
            Target = $"J-Flash · {chip.Groups[1].Value}";
            if (o.Probe.Length > 0)
            {
                if (!Regex.IsMatch(o.Probe, "^[0-9]{1,12}$")) throw new InvalidDataException("J-Link 序列号必须是数字。");
                Arguments.Add("-usb" + o.Probe);
            }
            Arguments.Add("-openprj" + o.Config);
            Arguments.Add("-open" + o.File + (bin ? $",0x{Blocks[0].Address:X8}" : ""));
            if (program) Arguments.AddRange(["-erasesectors", "-programverify"]);
            else Arguments.Add("-verify");
            if (program && o.Run) Arguments.Add("-startapp");
            Arguments.Add("-exit");
            Warning = "按 J-Flash 工程选中的扇区擦除，可能包括固件以外的数据。请先核对所选扇区、探针及初始化脚本。需要有效烧录许可。";
        }
        else
        {
            Arguments.AddRange(["-d", o.File]);
            if (bin) Arguments.Add($"0x{Blocks[0].Address:X8}");
            if (program) Arguments.Add("-v");
            if (program && o.Run) Arguments.Add("-rst");
            Warning = "由 CubeProgrammer 确认器件容量并擦写相关扇区。共用扇区的数据可能丢失，请先核对芯片与地址。";
        }
        Details.Add(Target + (o.Probe.Length == 0 ? " · 请仅连接一个探针" : $" · SN {o.Probe}"));
    }

    public async Task RunAsync(string exe, Action<string> report)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in Arguments) info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new IOException("无法启动烧录工具。");
        async Task Drain(StreamReader input)
        {
            while (await input.ReadLineAsync().ConfigureAwait(false) is { } row)
                if (!string.IsNullOrWhiteSpace(row)) report(row);
        }
        await Task.WhenAll(Drain(child.StandardOutput), Drain(child.StandardError), child.WaitForExitAsync()).ConfigureAwait(false);
        if (child.ExitCode != 0) throw new IOException($"厂商工具返回 {child.ExitCode}。请核对驱动、工程和授权，检查实际芯片状态。");
    }

    public void Dispose()
    {
        foreach (var f in _locks) f.Dispose();
        _locks.Clear();
    }
}
