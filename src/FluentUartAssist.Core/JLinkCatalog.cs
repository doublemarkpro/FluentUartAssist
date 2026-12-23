using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record JLinkTarget(string Name, string Core, int FlashKiB, bool MultipleRegions = false)
{
    public string Detail => FlashKiB > 0 ? $"{Core}  ·  Flash{(MultipleRegions ? " 首区" : "")} {FlashKiB} KiB" : Core;
    public override string ToString() => Name;
}

// Query the installed Commander's device database. The older J-Flash MCU.csv
// omits newer families, and a list shipped with the app would drift from the DLL.
public static partial class JLinkCatalog
{
    [GeneratedRegex("""^\s*"[^"]*"\s*,\s*"(STM32[A-Z0-9][A-Z0-9_-]{2,40})"\s*,\s*"([^"]{1,64})"\s*,\s*(.*)$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceRow();

    [GeneratedRegex(@"\{\s*0x08000000\s*,\s*0x([0-9A-F]{1,8})\s*\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MainFlash();

    [GeneratedRegex(@"\{\s*0x08[0-9A-F]{6}\s*,", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FlashRegion();

    public static JLinkTarget[] Parse(IEnumerable<string> lines)
    {
        var devices = new SortedDictionary<string, JLinkTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            if (line.Length > 8192) continue;
            var match = DeviceRow().Match(line);
            if (!match.Success) continue;
            string name = match.Groups[1].Value.ToUpperInvariant();
            // Do not add aliases, external memories or option-byte regions to capacity.
            var flash = MainFlash().Match(match.Groups[3].Value);
            int size = flash.Success && uint.TryParse(flash.Groups[1].Value, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out uint bytes) ? (int)(bytes / 1024) : 0;
            devices.TryAdd(name, new(name, match.Groups[2].Value.Trim(), size,
                FlashRegion().Count(match.Groups[3].Value) > 1));
        }
        return devices.Values.ToArray();
    }

    public static JLinkTarget[] Search(JLinkTarget[] devices, string text, string[] recent)
    {
        string key = text.Trim().ToUpperInvariant();
        if ("STM32".StartsWith(key, StringComparison.Ordinal)) key = "";
        else if (key.StartsWith("STM32", StringComparison.Ordinal)) key = key[5..];
        int Rank(JLinkTarget target)
        {
            string suffix = target.Name[5..];
            if (suffix == key) return 0;
            if (suffix.StartsWith(key, StringComparison.Ordinal)) return 1;
            if (suffix.Contains(key, StringComparison.Ordinal)) return 2;
            // A complete package/order code may include a trailing package and temperature grade.
            return key.StartsWith(suffix, StringComparison.Ordinal) ? 3 : 4;
        }
        return devices.Select(d => (Device: d, Score: Rank(d), Last: Array.IndexOf(recent, d.Name)))
            .Where(x => x.Score < 4).OrderBy(x => x.Score).ThenBy(x => x.Last < 0 ? int.MaxValue : x.Last)
            .Take(40).Select(x => x.Device).ToArray();
    }

    public static bool IsPartial(JLinkTarget[] devices, string model) =>
        devices.Length != 0 && !devices.Any(d => d.Name.Equals(model, StringComparison.OrdinalIgnoreCase)) &&
        Search(devices, model, []).Length != 0;

    public static bool IsCommander(string path) =>
        string.Equals(Path.GetFileName(path), "JLink.exe", StringComparison.OrdinalIgnoreCase);

    public static async Task<JLinkTarget[]> ReadAsync(string tool, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(tool) || tool.StartsWith(@"\\", StringComparison.Ordinal) ||
            !(IsCommander(tool) || Path.GetFileName(tool).Equals("JFlash.exe", StringComparison.OrdinalIgnoreCase)) || !File.Exists(tool))
            throw new FileNotFoundException("请在设置中选择本机 SEGGER 安装目录的 JLink.exe 或 JFlash.exe。");
        string commander = Path.Combine(Path.GetDirectoryName(tool)!, "JLink.exe");
        if (!File.Exists(commander)) throw new FileNotFoundException("同目录未找到 JLink.exe，请检查 J-Link 软件包。");
        string folder = Directory.CreateTempSubdirectory("FluentBench-Devices-").FullName;
        const string script = "list.jlink", output = "devices.txt";
        string file = Path.Combine(folder, output);
        try
        {
            // No query text or user paths enter the script. This batch command
            // only exports names. Never select a probe, connect or reset here.
            File.WriteAllText(Path.Combine(folder, script), "ExpDevList \"" + output + "\"\r\nExit\r\n");
            var start = new ProcessStartInfo(commander)
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-AutoConnect", "0", "-NoGui", "1", "-ExitOnError", "1", "-CommandFile", script }
            };
            using var child = Process.Start(start) ?? throw new IOException("无法读取 J-Link 型号库。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new IOException("读取 J-Link 型号库超时。");
            }
            if (child.ExitCode != 0 || !File.Exists(file) || new FileInfo(file).Length > 32 * 1024 * 1024)
                throw new IOException("J-Link 未能导出型号库。");
            var result = Parse(File.ReadLines(file));
            if (result.Length == 0) throw new InvalidDataException("本机型号库未列出可用的 STM32 型号。");
            return result;
        }
        finally
        {
            try
            {
                File.Delete(file);
                File.Delete(Path.Combine(folder, script));
                Directory.Delete(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
