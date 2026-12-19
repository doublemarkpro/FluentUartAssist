using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed partial class FlashPlan
{
    private void BuildCube(FlashOptions o, MspStep steps, List<Slot> files)
    {
        bool st = o.Backend == FlashBackend.CubeStLink;
        Target = st ? "STM32 · ST-LINK · SWD" : "STM32 · J-Link · SWD";
        if (o.Detected is { } active)
        {
            if (!st || !active.Probe.Equals(o.Probe,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("探针序列号与识别结果不符。");
            active.Sectors(Blocks);
            Target = active.Label;
            Details.Add(Target);
        }
        var connect = new List<string> { "-c", st ? "port=SWD" : "port=JLINK" };
        if (st && o.Probe.Length > 0)
        {
            if (!Regex.IsMatch(o.Probe, @"\A[0-9A-Fa-f]{1,32}\z")) throw new InvalidDataException("ST-LINK 序列号应为十六进制。");
            connect.Add("sn=" + o.Probe);
        }
        if (steps == MspStep.None) Commands.Add(new(MspStep.None, "识别", [.. connect]));
        foreach (var step in MspWorkflow.Order.Where(s => steps.HasFlag(s)))
        {
            if (step == MspStep.Erase)
            {
                var device = o.Detected ?? StmErase.Project("",o.Layout);
                var sectors = StmErase.Select(o, device, Blocks).Select(p=>p.Index).ToArray();
                string where = $"{(o.Detected == null ? StmFlash.LayoutNames[(int)o.Layout] : Target)} · 扇区 {StmFlash.Describe(sectors)}";
                Warning = $"{where}\n请核对扇区号与布局。整扇区擦除，共用扇区的其他数据会丢失。";
                Details.Add(where);
                // Stay below Windows' command line limit, including unusually small flash pages.
                foreach (var group in sectors.Chunk(256))
                    Commands.Add(new(step, "扇区 " + StmFlash.Describe(group),
                        [.. connect, "-e", .. group.Select(n => n.ToString())]));
            }
            else if (step == MspStep.Reset) Commands.Add(new(step, "复位运行", [.. connect, "-rst"]));
            else foreach (var slot in files)
            {
                if (step == MspStep.Write)
                {
                    // A second implicit erase could destroy the previously programmed BOOT image.
                    string[] address = slot.Base is string addr ? [addr] : [];
                    Commands.Add(new(step, slot.Name, [.. connect, "--skipErase", "-d", slot.File.Path, .. address]));
                }
                else
                {
                    // CLI -v is coupled to a download. Independent verification must be read-only.
                    foreach (var block in slot.File.Blocks)
                        Commands.Add(new(step, $"{slot.Name} · 0x{block.Address:X8}",
                            [.. connect, "-u", $"0x{block.Address:X8}", $"0x{block.Data.Length:X}"],
                            new(block.Address, block.Data.Length, step == MspStep.Verify ? block.Data : null)));
                }
            }
        }
    }

    private void BuildJFlash(FlashOptions o, MspStep steps, List<Slot> files)
    {
        if (!o.Config.EndsWith(".jflash", StringComparison.OrdinalIgnoreCase) || files.Any(s => s.File.Path.Contains(',')))
            throw new InvalidDataException("请选择 .jflash 工程，固件路径不能含逗号。");
        Hold(o.Config);
        var config = Encoding.UTF8.GetString(FirmwareFile.ReadLimited(o.Config, 2 * 1048576));
        var chip = Regex.Match(config, @"(?im)^\s*(?:ChipName|DeviceName|Device)\s*=[^\r\n]*?\b(STM32[A-Z0-9_\-]+)");
        if (!chip.Success) throw new InvalidDataException("工程未声明 STM32 芯片，请先用 J-Flash 保存内部 Flash 工程。");
        Target = $"J-Flash · {chip.Groups[1].Value}";
        var project = new List<string>();
        if (o.Probe.Length > 0)
        {
            if (!Regex.IsMatch(o.Probe, @"\A[0-9]{1,12}\z")) throw new InvalidDataException("J-Link 序列号必须是数字。");
            project.Add("-usb" + o.Probe);
        }
        project.Add("-openprj" + o.Config);
        string part = chip.Groups[1].Value;
        string[] probe = o.Probe.Length == 0 ? [] : ["-SelectEmuBySN",o.Probe];
        string[] commander = ["-Device", part, "-If", "SWD", "-Speed", "1000", "-NoGui", "1",
            "-ExitOnError","1", "-AutoConnect","1", .. probe, "-CommandFile"];
        if (steps.HasFlag(MspStep.Erase))
        {
            var map = StmErase.Project(part,o.Layout);
            var pages = StmErase.Select(o,map,Blocks);
            var script = new StringBuilder();
            for (int i = 0; i < pages.Length; i++)
            {
                int first = pages[i].Start;
                while (i+1 < pages.Length && pages[i+1].Start == pages[i].End) i++;
                script.AppendLine($"Erase 0x{first:X8} 0x{pages[i].End-1:X8}");
            }
            string label = "扇区 " + StmFlash.Describe(pages.Select(p=>p.Index).ToArray());
            Details.Add(label + "\n" + script);
            Warning = $"J-Link Commander · SWD · {label}\n{script}请核对芯片与扇区，扇区内其他数据会丢失。";
            Commands.Add(new(MspStep.Erase,label,commander,null,script.ToString()));
        }
        if (steps == MspStep.None) Commands.Add(new(MspStep.None, "连接", [.. project, "-connect", "-exit"]));
        foreach (var step in MspWorkflow.Order.Where(s => steps.HasFlag(s)))
        {
            if (step is MspStep.Write or MspStep.Verify)
            {
                foreach (var slot in files)
                    Commands.Add(new(step, slot.Name, [.. project, "-open" + slot.JPath,
                        step == MspStep.Write ? "-program" : "-verify", "-exit"]));
            }
            else if (step == MspStep.Blank)
            {
                foreach (var file in files)
                    foreach (var block in file.File.Blocks)
                        Commands.Add(new(step, file.Name, commander, new(block.Address,block.Data.Length,null),
                            $"SaveBin \"{{output}}\" 0x{block.Address:X8} 0x{block.Data.Length:X}"));
            }
            else if (step == MspStep.Reset)
                Commands.Add(new(step, "启动应用", [..project,"-startapp","-exit"]));
        }
    }

    private void BuildDsp(FlashOptions o, FlashOperation op, MspStep steps)
    {
        if (op == FlashOperation.Identify) throw new InvalidOperationException("请在 CCS 中检查 XDS 连接。");
        Target = o.Model;
        if (op != FlashOperation.Preview || o.Config.Length > 0)
        {
            if (!o.Config.EndsWith(".ccxml", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请在设置 → 固件烧录中选择 .ccxml 目标配置。");
            Hold(o.Config);
            Target = C2000Image.CheckTarget(FirmwareFile.ReadLimited(o.Config, 2 * 1048576), o.Model);
        }
        string[] connect = ["flash", "-c", o.Config, "-t", "180", "-e"];
        if (steps != MspStep.Reset)
        {
            if (Path.GetExtension(o.File).ToLowerInvariant() is not (".out" or ".elf") || o.File.Contains(','))
                throw new InvalidDataException("请选择 C28x .out / .elf 文件，路径不能含逗号。");
            Hold(o.File);
            var bytes = FirmwareFile.ReadLimited(o.File);
            var img = C2000Image.Parse(bytes, o.Model);
            Details.Add($"{Path.GetFileName(o.File)}  ·  {img.Format}  ·  {img.WordCount:N0} 字\nSHA-256  {Convert.ToHexString(SHA256.HashData(bytes))}");
            Details.Add($"{Target}  ·  扇区 {img.Sectors}  ·  {Path.GetFileName(o.Config)}");
            if (steps.HasFlag(MspStep.Erase))
            {
                var selection = new List<string>();
                foreach (char c in Target == "F2806" ? "ABCD" : "ABCDEFGH")
                    selection.AddRange(["-s", $"FlashSector{c}={(img.Sectors.Contains(c) ? 1 : 0)}"]);
                Commands.Add(new(MspStep.Erase, "扇区 " + img.Sectors, [.. connect, .. selection, "-b", "Erase"]));
                Warning = $"将整扇区擦除 {img.Sectors}，扇区内未写入的内容会丢失。请核对 .ccxml、探针及板上时钟。";
            }
            if (steps.HasFlag(MspStep.Blank))
            {
                foreach (char sector in img.Sectors)
                {
                    int start = 0x3F6000 - (sector - 'A') * 0x2000;
                    Commands.Add(new(MspStep.Blank, "扇区 " + sector,
                        ["memory", "-c", o.Config, "-t", "180", "-s", "16", "-r", $"0x{start:X},0x2000", "-o"],
                        new(start, 0x4000, null, 2)));
                }
            }
            if (steps.HasFlag(MspStep.Write))
                Commands.Add(new(MspStep.Write, "编程并内部校验", [.. connect, "-s", "FlashOperations=Program, Verify", "-f", o.File]));
            if (steps.HasFlag(MspStep.Verify))
                Commands.Add(new(MspStep.Verify, "校验映像", [.. connect, "-v", o.File]));
        }
        if (steps.HasFlag(MspStep.Reset))
            Commands.Add(new(MspStep.Reset, "CPU 复位并运行", [.. connect, "-r", "0", "-u"]));
    }
}
