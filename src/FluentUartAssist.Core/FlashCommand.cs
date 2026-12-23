using System.Diagnostics;

namespace FluentUartAssist.Core;

public sealed record FlashReadCheck(int Address, int Length, byte[]? Expected, int Unit = 1)
{
    public void Check(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Length)
            throw new IOException($"0x{Address:X} 读回长度不符，预期 {Length} B，实读 {bytes.Length} B。");
        for (int i = 0; i < Length; i++)
        {
            byte value = Expected?[i] ?? 0xFF;
            if (bytes[i] != value)
                throw new IOException($"0x{Address + i / Unit:X} 期望 {value:X2}，实读 {bytes[i]:X2}。");
        }
    }
}

public sealed record FlashCommand(MspStep Step, string Label, string[] Arguments, FlashReadCheck? Readback = null,
    string? Commander = null, FlashBlock[]? Download = null)
{
    public async Task RunAsync(string exe, Action<string> report)
    {
        if (Commander != null) exe = Path.Combine(Path.GetDirectoryName(exe)!, "JLink.exe");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in Arguments) info.ArgumentList.Add(arg);
        var temp = Readback != null || Commander != null ? Directory.CreateTempSubdirectory("FluentBench-").FullName : null;
        var output = Readback == null ? null : Path.Combine(temp!, "read.bin");
        var script = Commander == null ? null : Path.Combine(temp!, "range.jlink");
        var image = Download == null ? null : Path.Combine(temp!, "image.hex");
        try
        {
            // Use fixed ASCII file names relative to an isolated directory.
            // Neither a firmware path nor user-entered text goes into Commander scripts.
            using var lockedImage = image == null ? null :
                await Task.Run(() => StageImage(image, Download!)).ConfigureAwait(false);
            if (script != null)
            {
                info.WorkingDirectory = temp!;
                File.WriteAllText(script, Commander!.Replace("{output}", "read.bin") + "\r\nExit\r\n");
                info.ArgumentList.Add(Path.GetFileName(script));
            }
            else if (output != null) info.ArgumentList.Add(output);
            using var lockedScript = script == null ? null : File.OpenRead(script);
            using var child = Process.Start(info) ?? throw new IOException("无法启动烧录工具。");
            async Task Drain(StreamReader input)
            {
                while (await input.ReadLineAsync().ConfigureAwait(false) is { } row)
                    if (!string.IsNullOrWhiteSpace(row)) report(row);
            }
            await Task.WhenAll(Drain(child.StandardOutput), Drain(child.StandardError), child.WaitForExitAsync()).ConfigureAwait(false);
            if (child.ExitCode != 0)
            {
                string hint = Commander != null
                    ? "请核对芯片型号、J-Link 序列号、目标供电和 SWD 接线。"
                    : "请核对驱动、工程和授权，检查实际芯片状态。";
                throw new IOException($"{Label} · 厂商工具返回 {child.ExitCode}。{hint}");
            }
            if (output != null) Readback!.Check(FirmwareFile.ReadLimited(output));
        }
        finally
        {
            if (output != null) File.Delete(output);
            if (script != null) File.Delete(script);
            if (image != null) File.Delete(image);
            if (temp != null) Directory.Delete(temp);
        }
    }

    private static FileStream StageImage(string path, FlashBlock[] blocks)
    {
        byte[] hex = System.Text.Encoding.ASCII.GetBytes(MspImage.ToHex(blocks, StmFlash.End));
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            file.Write(hex);
        var locked = File.OpenRead(path);
        try
        {
            if (!FirmwareFile.ReadLimited(path, hex.Length).AsSpan().SequenceEqual(hex))
                throw new IOException("直烧映像已改变，已停止。");
            return locked;
        }
        catch { locked.Dispose(); throw; }
    }
}

public sealed partial class FlashPlan
{
    // An in-flight vendor erase/program command must finish. Stop only at command boundaries.
    public async Task RunStepsAsync(Func<FlashCommand, Task> execute, Action<MspProgress> update, CancellationToken token)
    {
        if (Commands.Count == 0) throw new InvalidOperationException("没有可执行的厂商命令。");
        foreach (var group in Commands.GroupBy(c => c.Step))
        {
            token.ThrowIfCancellationRequested();
            var clock = Stopwatch.StartNew();
            int done = 0, count = group.Count();
            if (group.Key != MspStep.None) update(new(group.Key, 0, clock.Elapsed));
            foreach (var command in group)
            {
                token.ThrowIfCancellationRequested();
                await execute(command);
                if (group.Key != MspStep.None) update(new(group.Key, ++done * 100 / count, clock.Elapsed));
            }
        }
    }
}
