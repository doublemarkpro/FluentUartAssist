using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

// Numeric values follow CubeProgrammer_API.h debugConnectMode.
public enum StLinkMode { Normal = 0, HotPlug = 1, UnderReset = 2 }

public static class StLinkConnection
{
    public static readonly int[] Rates = [0, 24000, 8000, 4000, 3300, 2000, 1800, 1200, 1000, 950, 480, 240, 125, 100, 50, 25, 15, 5];
    public static readonly string[] Modes = ["正常连接", "热连接", "Under Reset"];
    public static string RateLabel(int khz) => khz == 0 ? "自动" : $"{khz} kHz";

    public static string ModeName(FlashOptions options)
    {
        if (!Rates.Contains(options.SwdKHz)) throw new InvalidDataException("请选择有效的 SWD 频率。");
        return options.StMode switch
        {
            StLinkMode.Normal => "NORMAL",
            StLinkMode.HotPlug => "HOTPLUG",
            StLinkMode.UnderReset => "UR",
            _ => throw new InvalidDataException("请选择有效的 ST-LINK 连接模式。")
        };
    }

    public static string[] BridgeArguments(FlashOptions options) =>
        [options.Probe, ModeName(options), options.SwdKHz.ToString(System.Globalization.CultureInfo.InvariantCulture)];
}

public sealed record StmPage(int Index, int Start, int Size)
{
    public int End => checked(Start + Size);
}

public sealed record StmDevice(string Name, int Id, string Probe, StmPage[] Pages)
{
    public int? SelectedKHz { get; init; }
    public string Label => $"{Name} · ID 0x{Id:X3} · {Pages.Sum(p => p.Size) / 1024} KiB · {Pages.Length} 扇区";

    public static StmDevice Parse(string output)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var chip = lines.SingleOrDefault(l => l.StartsWith("CHIP\t"))?.Split('\t');
        if (chip?.Length != 5 || !Regex.IsMatch(chip[1], @"\A[0-9A-Fa-f]{1,32}\z") ||
            !int.TryParse(chip[2], out int id) || id <= 0 || !int.TryParse(chip[4], out int capacity) || capacity <= 0)
            throw new InvalidDataException("芯片标识或容量读取失败。");
        var pages = new List<StmPage>();
        foreach (var line in lines.Where(l => l.StartsWith("PAGE\t")))
        {
            var values = line.Split('\t');
            if (values.Length != 4 || !int.TryParse(values[1], out int i) || i < 0 ||
                !int.TryParse(values[2], out int start) || !int.TryParse(values[3], out int size) || size <= 0)
                throw new InvalidDataException("无效的扇区表。");
            if (start >= StmFlash.Start && start < StmFlash.End) pages.Add(new(i, start, size));
        }
        var sorted = pages.OrderBy(p => p.Start).ToArray();
        if (sorted.Length == 0 || sorted[0].Start != StmFlash.Start ||
            sorted.Select(p => p.Index).Distinct().Count() != sorted.Length ||
            sorted.Where((p, i) => p.Size > StmFlash.End - p.Start || i > 0 && sorted[i - 1].End > p.Start).Any())
            throw new InvalidDataException("内部 Flash 扇区编号重复或地址异常，无法安全确定擦除范围。");
        int bytes = sorted.Sum(p => p.Size);
        if (capacity != bytes && capacity * 1024L != bytes)
            throw new InvalidDataException("设备容量与扇区表不匹配，已停止。");
        var rate = lines.SingleOrDefault(l => l.StartsWith("SWD\t"));
        if (rate == null) return new(chip[3], id, chip[1], sorted);
        if (!int.TryParse(rate[4..], out int khz) || khz is < 1 or > 24000)
            throw new InvalidDataException("调试器返回的 SWD 频率无效。");
        return new(chip[3], id, chip[1], sorted) { SelectedKHz = khz };
    }

    public int[] Sectors(IEnumerable<FlashBlock> data)
    {
        var ids = new SortedSet<int>();
        foreach (var block in data)
        {
            int at = block.Address;
            int lo = 0, hi = Pages.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (Pages[mid].End <= at) lo = mid + 1; else hi = mid;
            }
            while (at < block.End)
            {
                if (lo == Pages.Length || Pages[lo].Start > at)
                    throw new InvalidDataException($"0x{at:X8} 不在已识别芯片的 Flash 内。");
                ids.Add(Pages[lo].Index);
                at = Pages[lo++].End;
            }
        }
        return ids.ToArray();
    }

    public static async Task<StmDevice> Inspect(FlashOptions o, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(o.Tool) || !File.Exists(o.Tool) ||
            !Path.GetFileName(o.Tool).Equals(FlashPlan.Exe(FlashBackend.CubeStLink), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本机安装的 STM32_Programmer_CLI.exe。");
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "CubeBridge.exe"))
        {
            WorkingDirectory = Path.GetDirectoryName(o.Tool)!,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        foreach (var argument in StLinkConnection.BridgeArguments(o)) info.ArgumentList.Add(argument);
        using var child = Process.Start(info) ?? throw new IOException("无法启动 STM32 识别进程。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var read = child.StandardOutput.ReadToEndAsync();
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill();
            token.ThrowIfCancellationRequested();
            throw new IOException("调试器识别超时。");
        }
        string text = await read;
        if (child.ExitCode != 0) throw new IOException(text.Split("ERROR\t").Skip(1).LastOrDefault()?.Trim() ?? "CubeProgrammer 识别失败，请检查 x64 版本。");
        var detected = Parse(text);
        if (o.SwdKHz > 0 && (detected.SelectedKHz == null || detected.SelectedKHz > o.SwdKHz))
            throw new IOException("无法确认所选 SWD 频率，请检查 CubeBridge 版本和调试器。");
        return detected;
    }
}
