using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentUartAssist.Core;

public sealed record DataFormat(string Id, string Group, string Name, string FileName, string[] Variants)
{
    public void Validate()
    {
        static bool Label(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 160 && !text.Any(char.IsControl);
        if (!Label(Id) || !Label(Group) || !Label(Name) || !Label(FileName) ||
            Variants is not { Length: >= 1 and <= 128 } || !Variants.All(Label) ||
            FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || FileName.IndexOfAny(['/', '\\', ':']) >= 0 ||
            FileName.Trim() != FileName || FileName.EndsWith('.') ||
            !new[] { ".dat", ".bin", ".bak", ".raw", ".rec", ".data", ".log" }.Contains(Path.GetExtension(FileName), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("文件格式或文件名无效。输出支持 DAT、BIN、BAK、RAW、REC、DATA、LOG。");
    }
}

public sealed record FileJob(string Action, string Format = "", string Input = "", string Output = "",
    long Offset = 0, int Limit = 40, string Kind = "", string Template = "", int Variant = 0,
    long Count = 100, string Start = "", string Interval = "1", uint Seed = 1, bool Preview = false);

public sealed record FileReply
{
    public string? Error { get; init; }
    public string Notice { get; init; } = "";
    public string Name { get; init; } = "";
    public DataFormat[] Formats { get; init; } = [];
    public bool Templates { get; init; }
    public string Format { get; init; } = "";
    public int Variant { get; init; }
    public long Count { get; init; }
    public uint Seed { get; init; }
    public string Start { get; init; } = "";
    public string Interval { get; init; } = "";
    public string[] Columns { get; init; } = [];
    public string[][] Rows { get; init; } = [];
    public long Total { get; init; }
    public int RecordBytes { get; init; }
    public int HeaderBytes { get; init; }
    public int Trailing { get; init; }
    public string Header { get; init; } = "";

    public void Check(FileJob request)
    {
        if (!string.IsNullOrWhiteSpace(Error)) throw new InvalidDataException(Error);
        if (request.Action == "catalog")
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Formats is not { Length: >= 1 and <= 2048 } ||
                Formats.Any(f => f == null) || Formats.DistinctBy(f => f.Id).Count() != Formats.Length)
                throw new InvalidDataException("扩展未返回有效的格式列表。");
            foreach (var fmt in Formats) fmt.Validate();
        }
        if (request.Action == "read" && (Total <= request.Offset || RecordBytes < 1 || HeaderBytes < 0 ||
            Trailing < 0 || Trailing >= RecordBytes || Columns is not { Length: >= 1 and <= 256 } ||
            Columns.Any(c => c == null || c.Length > 512) || Rows == null ||
            Rows.Length != Math.Min(request.Limit, Total - request.Offset) ||
            Rows.Any(r => r == null || r.Length != Columns.Length || r.Any(c => c == null || c.Length > 16384))))
            throw new InvalidDataException("解析结果的行数、列数或记录长度无效。");
    }
}

// Registration is an explicit, local user decision. Never deserialize executable paths from a project or layout.
public sealed record FileProvider(string Executable, string Sha256, bool AutoConnect = true)
{
    public static FileProvider ReadRegistration(string path)
    {
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException("扩展登记过大。");
        var provider = JsonSerializer.Deserialize<FileProvider>(File.ReadAllText(path));
        if (provider == null || string.IsNullOrWhiteSpace(provider.Executable) || provider.Sha256 is not { Length: 64 })
            throw new InvalidDataException("扩展登记无效，请重新加载。");
        ValidatePath(provider.Executable);
        return provider;
    }

    private static void ValidatePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本地 EXE 文件。");
    }

    public static FileProvider Identify(string path)
    {
        ValidatePath(path);
        using var file = File.OpenRead(path);
        return new(path, Convert.ToHexString(SHA256.HashData(file)));
    }

    public async Task<FileReply> InvokeAsync(FileJob request, CancellationToken token)
    {
        ValidatePath(Executable);
        using var locked = File.OpenRead(Executable);
        if (Convert.ToHexString(SHA256.HashData(locked)) != Sha256)
            throw new InvalidDataException("扩展文件已变化。请核对来源后重新加载。");
        using var process = new Process
        {
            StartInfo = new(Executable)
            {
                ArgumentList = { "--fluentbench-files-v1" }, UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(Executable)!,
                RedirectStandardInput = true, RedirectStandardOutput = true
            }
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        token.ThrowIfCancellationRequested();
        process.Start();
        try
        {
            var ct = timeout.Token;
            await process.StandardInput.BaseStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(request), ct);
            process.StandardInput.Close();
            using var output = new MemoryStream();
            byte[] block = new byte[32768];
            while (await process.StandardOutput.BaseStream.ReadAsync(block, ct) is int n && n > 0)
            {
                if (output.Length + n > 8 * 1024 * 1024) throw new InvalidDataException("扩展响应超过 8 MiB。");
                output.Write(block, 0, n);
            }
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidDataException($"扩展退出，代码 {process.ExitCode}。");
            var response = JsonSerializer.Deserialize<FileReply>(output.GetBuffer().AsSpan(0, (int)output.Length))
                ?? throw new InvalidDataException("扩展未返回结果。");
            response.Check(request);
            return response;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("扩展执行超时，已终止本次操作。"); }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                await process.WaitForExitAsync();
            }
        }
    }
}

public sealed class DataFileEngine
{
    private readonly FileProvider? _provider;
    public RecordLayout? Layout { get; }
    public FileReply Catalog { get; }

    public DataFileEngine(RecordLayout layout)
    {
        layout.Validate();
        Layout = layout;
        Catalog = new() { Name = "通用定长", Formats = [layout.Format] };
    }

    private DataFileEngine(FileProvider provider, FileReply catalog) => (_provider, Catalog) = (provider, catalog);
    public static async Task<DataFileEngine> ConnectAsync(FileProvider provider, CancellationToken token) =>
        new(provider, await provider.InvokeAsync(new("catalog"), token));

    private async Task<FileReply> RunAsync(FileJob job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_provider != null) return await _provider.InvokeAsync(job, token);
        var reply = Layout!.Execute(job, token);
        reply.Check(job);
        return reply;
    }

    public async Task<FileReply> TemplateAsync(string path, CancellationToken token)
    {
        if (!Catalog.Templates) throw new InvalidOperationException("当前引擎不支持生成模板。");
        var reply = await RunAsync(new("template", Template: path), token);
        if (Catalog.Formats.FirstOrDefault(f => f.Id == reply.Format) is not { } fmt ||
            (uint)reply.Variant >= fmt.Variants.Length || reply.Count <= 0 || string.IsNullOrWhiteSpace(reply.Start) ||
            string.IsNullOrWhiteSpace(reply.Interval)) throw new InvalidDataException("模板不匹配。");
        return reply;
    }

    public async Task<FileReply> ReadAsync(string format, string path, long offset, CancellationToken token)
    {
        if (offset < 0 || !Catalog.Formats.Any(f => f.Id == format)) throw new ArgumentException("请选择格式和有效起始行。");
        var request = new FileJob("read", format, path, Offset: offset);
        return await RunAsync(request, token);
    }

    // Write into an isolated directory on the destination volume. Publish only completed files and never replace an original.
    public async Task<(string Path, FileReply Result)> WriteAsync(FileJob job, string folder, CancellationToken token, bool overwrite = false)
    {
        var fmt = Catalog.Formats.Single(f => f.Id == job.Format);
        bool preview = job.Preview;
        bool generate = job.Action == "generate";
        if (generate ? job.Count < 1 || job.Count > uint.MaxValue || (uint)job.Variant >= fmt.Variants.Length :
            job.Action != "export" || preview || job.Kind != "csv")
            throw new ArgumentException("请检查输出类型、条数和生成方式。");
        string name = generate ? fmt.FileName : Path.GetFileNameWithoutExtension(job.Input) + "." + job.Kind;
        string dest = Path.Combine(folder, name);
        bool replace = overwrite && generate && !preview;
        if (!preview && !replace && File.Exists(dest)) throw new IOException("目标文件已存在。请换目录或使用空目录。");
        string staging = Path.Combine(folder, ".fb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        string temp = Path.Combine(staging, name);
        try
        {
            var reply = await RunAsync(job with { Output = temp }, token);
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0 || File.GetAttributes(temp).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("没有生成有效文件。");
            if (preview) return ("", (await ReadAsync(job.Format, temp, 0, token)) with { Notice = reply.Notice });
            token.ThrowIfCancellationRequested();
            File.Move(temp, dest, replace);
            return (dest, reply);
        }
        finally
        {
            // Only remove files created under this operation's unique staging path.
            try
            {
                if (!File.GetAttributes(staging).HasFlag(FileAttributes.ReparsePoint))
                {
                    File.Delete(temp);
                    foreach (var partial in Directory.EnumerateFiles(staging, "*.partial")) File.Delete(partial);
                    Directory.Delete(staging);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
