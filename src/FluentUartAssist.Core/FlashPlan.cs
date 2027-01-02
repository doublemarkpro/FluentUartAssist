namespace FluentUartAssist.Core;

public enum FlashBackend { Msp430, CubeStLink, JFlash, C2000, CubeJLink }
public enum FlashOperation { Program, Verify, Identify, Read, Reset, Preview }

public sealed record FlashOptions(FlashBackend Backend, string Tool, string Config, string Probe, string Model,
    string File, string Address, string Boot, string BootAddress, int Slots, int Interface, int Millivolts, int Speed, bool Run)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public StmDevice? Detected { get; init; }
    public StmLayout Layout { get; init; }
    public StLinkMode StMode { get; init; } = StLinkMode.HotPlug;
    public int SwdKHz { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public JLinkTarget? DirectTarget { get; init; }
    public C2000Probe? DspProbe { get; init; }
    public string[] RecentModels { get; init; } = [];
    // Preserve user-supplied CCXML paths in profiles saved before the probe selector existed.
    [System.Text.Json.Serialization.JsonIgnore]
    public C2000Probe EffectiveDspProbe => DspProbe ?? (string.IsNullOrWhiteSpace(Config) ? C2000Probe.XDS200 : C2000Probe.Custom);
    public bool StepWorkflow { get; init; }
    public MspStep? Steps { get; init; }
    public MspScope Scope { get; init; }
    public string RangeStart { get; init; } = "";
    public string RangeEnd { get; init; } = "";
    public bool SerialCheck { get; init; }
    public string Query { get; init; } = "";
    public string Match { get; init; } = "";
    public string Timeout { get; init; } = "10";
}

public sealed partial class FlashPlan : IDisposable
{
    private readonly List<FileStream> _locks = [];
    private string? _generatedConfig;
    public string ConnectionInfo { get; private set; } = "";
    public List<string> Details { get; } = [];
    public List<FlashCommand> Commands { get; } = [];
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

    // Retain read-only handles for the selected files until the vendor exits.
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

        if (!offline && op != FlashOperation.Preview)
        {
            string exe = Exe(o.Backend);
            if (!Path.GetFileName(o.Tool).Equals(exe, StringComparison.OrdinalIgnoreCase) &&
                !(msp && Path.GetFileName(o.Tool).Equals("MSP430-TI.dll", StringComparison.OrdinalIgnoreCase)) &&
                !(o.Backend == FlashBackend.JFlash && o.Config.Length == 0 && JLinkCatalog.IsCommander(o.Tool)))
                throw new InvalidDataException($"请指定本机可信的 {exe}。");
            Hold(o.Tool);
        }
        Target = o.Backend.ToString();
        if (msp && op is FlashOperation.Identify or FlashOperation.Read or FlashOperation.Reset) return;
        MspStep steps = op switch
        {
            FlashOperation.Program => o.Steps ?? (o.Run ? MspStep.All : MspStep.All & ~MspStep.Reset),
            FlashOperation.Verify => MspStep.Verify,
            FlashOperation.Reset => MspStep.Reset,
            FlashOperation.Preview or FlashOperation.Identify => MspStep.None,
            _ => throw new InvalidOperationException("不支持此操作。")
        };
        if (!msp && op == FlashOperation.Program)
            MspWorkflow.Create(steps, MspScope.Image, "", "");
        if (o.Backend == FlashBackend.C2000)
        {
            BuildDsp(o, op, steps, offline);
            return;
        }
        var files = new List<Slot>();
        void Include(string slot, string path, string addr)
        {
            if (path.Length == 0) throw new InvalidDataException($"请选择 {slot} 文件。");
            Hold(path);
            var file = msp ? FirmwareFile.Load(path, addr, MspImage.Limit) : StmFlash.Load(path, addr);
            files.Add(new(slot, file));
            Details.Add($"{slot} · {Path.GetFileName(path)} · {file.Blocks.Sum(b => b.Data.Length):N0} B\nSHA-256  {file.Digest}");
            Details.AddRange(file.Blocks.Take(12).Select(b => b.ToString()));
            if (file.Blocks.Length > 12) Details.Add($"… 共 {file.Blocks.Length} 段，结束地址 0x{file.Blocks[^1].End - 1:X}");
        }
        if (op != FlashOperation.Identify && steps != MspStep.Reset)
        {
            if (o.Slots is < 0 or > 2) throw new InvalidDataException("请至少勾选一个固件区。");
            if (o.Slots is 1 or 2) Include("BOOT", o.Boot, o.BootAddress);
            if (o.Slots != 1) Include("APP", o.File, o.Address);
            var image = files.SelectMany(x => x.File.Blocks);
            Blocks = msp ? MspImage.Merge(image) : FirmwareFile.Validate(image, StmFlash.End);
        }
        if (msp)
            Details.Add("实际主存储区与擦除粒度将在连接 FET 后复核。");
        else if (op == FlashOperation.Preview)
        {
            if (o.Backend is FlashBackend.CubeStLink or FlashBackend.CubeJLink && o.Layout != StmLayout.Unset)
                Details.Add($"擦除扇区 {StmFlash.Describe(StmFlash.Sectors(o.Layout, Blocks))}");
            Details.Add("仅检查文件及地址，尚未确认实际芯片容量、布局和工程选区。");
        }
        else
        {
            if (o.Backend == FlashBackend.JFlash)
            {
                BuildJFlash(o, steps, files, offline);
            }
            else if (o.Backend is FlashBackend.CubeStLink or FlashBackend.CubeJLink) BuildCube(o, steps, files);
            else throw new InvalidOperationException("未知烧录方式。");
            if (o.Slots == 0 && Blocks.Length > 0 && Blocks[0].Address == StmFlash.Start &&
                (steps & (MspStep.Write | MspStep.Erase)) != 0)
                Warning = "APP 从 0x08000000 开始，将操作首扇区。若板上有独立 BOOT，请取消并核对固件地址。\n" + Warning;
            Details.Add(Target + (o.Probe.Length == 0 ? " · 请仅连接一个调试器" : $" · SN {o.Probe}"));
        }
    }

    private sealed record Slot(string Name, FirmwareFile File)
    {
        public string? Base => File.Path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
            ? $"0x{File.Blocks[0].Address:X8}" : null;
        public string JPath => File.Path + (Base == null ? "" : "," + Base);
    }

    public void Dispose()
    {
        foreach (var f in _locks) f.Dispose();
        _locks.Clear();
        if (_generatedConfig is { } file)
        {
            _generatedConfig = null;
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
