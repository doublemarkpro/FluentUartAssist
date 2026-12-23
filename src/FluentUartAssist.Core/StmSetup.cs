namespace FluentUartAssist.Core;

// A local preflight only. Finding files and a USB interface does not confirm
// the board, programming license, SWD wiring, Flash layout or firmware.
public static class StmSetup
{
    public static string CheckFiles(FlashOptions options, string applicationFolder)
    {
        var backend = options.Backend;
        string tool = options.Tool;
        string expected = FlashPlan.Exe(backend);
        if (!Path.IsPathFullyQualified(tool) || !File.Exists(tool) ||
            !(Path.GetFileName(tool).Equals(expected, StringComparison.OrdinalIgnoreCase) ||
              backend == FlashBackend.JFlash && options.Config.Length == 0 && JLinkCatalog.IsCommander(tool)))
        {
            if (backend == FlashBackend.JFlash && options.Config.Length == 0) expected = "JLink.exe 或 JFlash.exe";
            return $"未找到 {expected}，请安装对应软件后点击「查找工具」或浏览选择。";
        }

        var folder = Path.GetDirectoryName(tool)!;
        if (backend == FlashBackend.JFlash)
        {
            if (!File.Exists(Path.Combine(folder, "JLink.exe")))
                return "已找到 JFlash.exe，同目录缺少 JLink.exe，请安装完整的 J-Link 软件包。";
            const string ready = "已找到 JFlash.exe 和 JLink.exe。";
            if (options.Config.Length == 0) return "已找到 JLink.exe。可按型号测试连接或直接烧录 BIN / HEX，无需工程。";
            if (!options.Config.EndsWith(".jflash", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathFullyQualified(options.Config) || !File.Exists(options.Config))
                return ready + "请重新选择本机的 .jflash 工程。";
            return ready + "工程型号为 " + FlashPlan.JFlashProjectDevice(options.Config) + "。";
        }
        if (backend == FlashBackend.CubeStLink)
        {
            if (!File.Exists(Path.Combine(applicationFolder, "CubeBridge.exe")))
                return "缺少 CubeBridge.exe，请重新安装或完整解压 FluentBench。";
            if (!File.Exists(Path.Combine(folder, "CubeProgrammer_API.dll")))
                return "CLI 同目录缺少 CubeProgrammer_API.dll，请安装完整的 STM32CubeProgrammer x64。";
            return "已找到 CubeProgrammer CLI、识别接口和 CubeBridge。";
        }
        if (backend == FlashBackend.CubeJLink)
            return "已找到 CubeProgrammer CLI。" +
                (options.Layout == StmLayout.Unset ? "擦除前还需选择并核对内部 Flash 布局。" : "请核对内部 Flash 布局。");
        throw new ArgumentException("请选择 STM32 烧录方式。");
    }

    public static bool ProbeInterface(bool st, string id, string service, string name)
    {
        var parts = id.ToUpperInvariant().Split('\\');
        if (parts.Length < 2 || parts[0] != "USB") return false;
        string device = parts[1];
        if (st)
        {
            // Match the debug interface only, ignoring VCP, bridge and DFU.
            return device is "VID_0483&PID_3748" or "VID_0483&PID_374A&MI_00" or "VID_0483&PID_374B&MI_00"
                or "VID_0483&PID_374E&MI_00" or "VID_0483&PID_374F&MI_00" or "VID_0483&PID_3752&MI_00"
                or "VID_0483&PID_3753&MI_00" or "VID_0483&PID_3754&MI_00" or "VID_0483&PID_3757&MI_00";
        }
        if (!device.StartsWith("VID_1366&", StringComparison.Ordinal)) return false;
        string label = name.Replace("-", "").ToUpperInvariant();
        return service.Equals("jlink", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("JLINK") && !label.Contains("CDC") && !label.Contains("UART") && !label.Contains("COM");
    }
}
