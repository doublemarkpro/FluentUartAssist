using System.Diagnostics;
using System.Text;

namespace FluentUartAssist.Core;

public sealed record MspDevice(string Name, int Start, int End, int Segment, bool Fram, string Port, int Millivolts)
{
    public override string ToString() =>
        $"{Name} · {Port} · {Millivolts} mV\n{(Fram ? "FRAM" : "Flash")}  0x{Start:X} – 0x{End - 1:X}  ·  {End - Start:N0} B";

    public int PageSize => Fram ? 512 : Segment;

    public int[] Pages(FlashBlock[] blocks)
    {
        if (!Name.StartsWith("MSP430", StringComparison.OrdinalIgnoreCase) || Start < 0x200 ||
            End > 0x100000 || End <= Start || ((Start | End) & 1) != 0)
            throw new InvalidDataException("MSP430 主存储区无效。");
        if (PageSize is < 2 or > 65536 || (PageSize & (PageSize - 1)) != 0 || !Fram && Start % PageSize != 0)
            throw new InvalidDataException("驱动未返回可信的扇区大小或对齐，无法按扇区操作。");
        var pages = new SortedSet<int>();
        foreach (var b in FirmwareFile.Validate(blocks, End))
        {
            if (b.Address < Start) throw new InvalidDataException($"0x{b.Address:X} 位于主存储区以外，已阻止操作。");
            for (int i = b.Address - (b.Address - Start) % PageSize; i < b.End; i += PageSize) pages.Add(i);
        }
        return pages.ToArray();
    }
}

public interface IMspMemory
{
    byte[] Read(int address, int length);
    void Erase(int address, int length);
    void EraseMain(int address, int length) => throw new NotSupportedException("不支持整主区擦除。");
    void Write(int address, byte[] bytes);
    void Reset();
}

public static class MspProgrammer
{
    // Cancellation is observed between complete sectors, never between erase and restore.
    public static void Apply(IMspMemory target, MspDevice device, FlashBlock[] image, bool verifyOnly, bool run,
        Action<string> log, CancellationToken token)
    {
        var sorted = FirmwareFile.Validate(image, device.End);
        var pages = device.Pages(sorted);
        int block = 0, changed = 0;
        for (int i = 0; i < pages.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int a = pages[i], n = Math.Min(device.PageSize, device.End - a);
            if (i % Math.Max(1, pages.Length / 50) == 0 || i == pages.Length - 1)
                log($"核对 {i + 1}/{pages.Length}  ·  0x{a:X} – 0x{a + n - 1:X}");
            try
            {
                var old = target.Read(a, n);
                if (old.Length != n) throw new IOException("读回长度错误。");
                var next = old.ToArray();
                while (block < sorted.Length && sorted[block].End <= a) block++;
                for (int k = block; k < sorted.Length && sorted[k].Address < a + n; k++)
                {
                    var b = sorted[k];
                    int from = Math.Max(a, b.Address);
                    b.Data.AsSpan(from - b.Address, Math.Min(b.End, a + n) - from).CopyTo(next.AsSpan(from - a));
                }
                if (next.AsSpan().SequenceEqual(old)) continue;
                if (!verifyOnly)
                {
                    token.ThrowIfCancellationRequested();
                    if (!device.Fram)
                    {
                        target.Erase(a, n);
                        var blank = target.Read(a, n);
                        if (blank.Length != n || blank.Any(x => x != 255)) throw new IOException("擦除后查空失败。");
                    }
                    target.Write(a, next);
                    old = target.Read(a, n);
                    changed++;
                }
                if (old.Length != n) throw new IOException("读回长度错误。");
                for (int j = 0; j < n; j++)
                    if (old[j] != next[j]) throw new IOException($"0x{a + j:X} 校验不符，期望 {next[j]:X2}，读回 {old[j]:X2}。");
            }
            catch (IOException e) { throw new IOException($"区块 0x{a:X} 失败，请检查目标。{e.Message}", e); }
        }
        log($"回读一致 · 共 {pages.Length} 块，改写 {changed} 块");
        token.ThrowIfCancellationRequested();
        if (run && !verifyOnly) { target.Reset(); log("已复位运行"); }
    }
}

public sealed class FetSession : IMspMemory, IAsyncDisposable
{
    private readonly Process _process;
    private readonly Action<string> _log;
    private bool _finished;
    public MspDevice Device { get; }

    private static Process Open(string dll, params string[] args)
    {
        if (!Path.IsPathFullyQualified(dll) || !File.Exists(dll) || !dll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("请选择本机可信的 32 位 TI MSPDebugStack DLL。");
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "FetBridge.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true, ArgumentList = { dll }
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("无法启动 FET 驱动进程。");
    }

    public static async Task<List<(string Port, bool Busy)>> PortsAsync(string dll)
    {
        using var process = Open(dll, "ports");
        var result = new List<(string, bool)>();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("枚举失败 · " + output.Trim());
        foreach (string line in output.Split('\n'))
            if (line.StartsWith("FREE ") || line.StartsWith("BUSY ")) result.Add((line[5..].Trim(), line.StartsWith("BUSY ")));
        return result;
    }

    public FetSession(string dll, string port, int protocol, int supply, int speed, Action<string> log)
    {
        _log = log;
        _process = Open(dll, "connect", port, protocol.ToString(), supply.ToString(), speed.ToString());
        try
        {
            var parts = Reply().Split('|');
            if (parts.Length != 7) throw new IOException("FET 识别结果无效。");
            Device = new(parts[0], int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]), parts[4] == "1",
                parts[5], int.Parse(parts[6]));
        }
        catch { _process.StandardInput.Close(); _process.WaitForExit(); _process.Dispose(); throw; }
    }

    private string Reply()
    {
        while (_process.StandardOutput.ReadLine() is { } line)
        {
            if (line.StartsWith("OK ")) return line[3..];
            if (line.StartsWith("ERR ")) throw new IOException(line[4..]);
            _log(line.StartsWith("LOG ") ? line[4..] : line);
        }
        throw new IOException("FET 驱动进程意外结束，请检查目标状态和驱动版本。");
    }
    private string Request(string cmd)
    {
        _process.StandardInput.WriteLine(cmd);
        return Reply();
    }
    public byte[] Read(int address, int length) => Convert.FromBase64String(Request($"read {address} {length}"));
    public void Erase(int address, int length) => Request($"erase {address} {length}");
    public void EraseMain(int address, int length) => Request($"main {address} {length}");
    public void Write(int address, byte[] bytes) => Request($"write {address} {bytes.Length} {Convert.ToBase64String(bytes)}");
    public void Reset() => Request("reset");
    public void Finish()
    {
        _process.StandardInput.Close();
        _finished = true;
        if (Reply() != "closed") throw new IOException("FET 会话未正常结束。");
    }
    public async ValueTask DisposeAsync()
    {
        if (!_finished) _process.StandardInput.Close();
        await _process.WaitForExitAsync().ConfigureAwait(false);
        _process.Dispose();
    }
}
