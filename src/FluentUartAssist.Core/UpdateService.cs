using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public enum ReleaseState { Empty, Current, Available, Throttled }
public sealed record UpdateSettings(bool Automatic = false, DateTimeOffset? LastAttempt = null,
    string? ETag = null, string? Cache = null)
{
    public bool Due(DateTimeOffset now) => Automatic && (LastAttempt == null || LastAttempt > now || now - LastAttempt >= TimeSpan.FromHours(24));
    public static UpdateSettings Load(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length < 1024 * 1024)
                return JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllBytes(path)) ?? new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return new();
    }
}

public sealed record ReleaseInfo(string Tag, string Notes, HashSet<string> Assets)
{
    public string Version => Tag.TrimStart('v');
    public string FileName(bool portable) => $"FluentUartAssist-{Version}-win-x64" + (portable ? ".zip" : "-setup.exe");
    public bool CanDownload(bool portable) => Assets.Contains(FileName(portable)) &&
        Assets.Contains("SHA256SUMS") && Assets.Contains("SHA256SUMS.sig");
}

public sealed record ReleaseCheck(ReleaseState State, UpdateSettings Settings, ReleaseInfo? Release = null);

public sealed class UpdateService
{
    private const string Repo = "doublemarkpro/FluentUartAssist";
    private const string Endpoint = "https://api.github.com/repos/" + Repo + "/releases/latest";
    private const int MaxPackage = 512 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly HttpClient _client;
    private readonly string _key;

    public UpdateService()
    {
        _client = Client;
        using var stream = typeof(UpdateService).Assembly.GetManifestResourceStream("UpdateKey.pem")!;
        using var reader = new StreamReader(stream);
        _key = reader.ReadToEnd();
    }

    internal UpdateService(HttpClient client, string key) => (_client, _key) = (client, key);

    private static bool Stable(string tag) => Regex.IsMatch(tag,
        @"\Av?(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant);

    private static HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("FluentUartAssist/" + typeof(UpdateService).Assembly.GetName().Version!.ToString(3));
        return request;
    }

    public async Task<ReleaseCheck> CheckAsync(string local, UpdateSettings settings, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        var token = timeout.Token;
        using var request = Request(new Uri(Endpoint));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (settings.Cache != null && EntityTagHeaderValue.TryParse(settings.ETag, out var etag))
            request.Headers.IfNoneMatch.Add(etag);
        var next = settings with { LastAttempt = DateTimeOffset.UtcNow };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new(ReleaseState.Empty, next with { ETag = null, Cache = null });
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter != null ||
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var left) && left.Contains("0")))
            return new(ReleaseState.Throttled, next);
        string json;
        if (response.StatusCode == HttpStatusCode.NotModified)
            json = settings.Cache ?? throw new InvalidDataException("缺少版本缓存，请重试。");
        else
        {
            response.EnsureSuccessStatusCode();
            json = Encoding.UTF8.GetString(await Small(response, 256 * 1024, token).ConfigureAwait(false));
            next = next with { ETag = response.Headers.ETag?.ToString(), Cache = json };
        }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            return new(ReleaseState.Empty, next);
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Stable(tag)) throw new InvalidDataException("无法识别 GitHub 正式版本号。");
        var release = new ReleaseInfo(tag, root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            root.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("name").GetString() ?? "").ToHashSet(StringComparer.Ordinal));
        var comparison = Version.Parse(release.Version).CompareTo(Version.Parse(local.Split('-')[0]));
        bool newer = comparison > 0 || comparison == 0 && local.Contains('-');
        return new(newer ? ReleaseState.Available : ReleaseState.Current, next, release);
    }

    private static async Task<byte[]> Small(HttpResponseMessage response, int limit, CancellationToken token)
    {
        using var memory = new MemoryStream();
        await CopyLimited(response, memory, limit, null, token).ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task CopyLimited(HttpResponseMessage response, Stream output, int limit,
        IProgress<long>? progress, CancellationToken token)
    {
        long? expected = response.Content.Headers.ContentLength;
        if (expected > limit) throw new InvalidDataException("响应大小超出限制。");
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[64 * 1024];
        long received = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            received += count;
            if (received > limit) throw new InvalidDataException("下载内容超出大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            progress?.Report(received);
        }
        if (received == 0 || expected != null && received != expected)
            throw new InvalidDataException("下载内容不完整，请重试。");
    }

    // Construct the URL from the pinned repository. Never follow asset links from metadata.
    private async Task<HttpResponseMessage> GetAsset(string tag, string name, CancellationToken token)
    {
        var uri = new Uri($"https://github.com/{Repo}/releases/download/{tag}/{name}");
        for (int hop = 0; hop < 4; hop++)
        {
            using var request = Request(uri);
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } destination)
                    throw new HttpRequestException($"GitHub 下载失败（HTTP {(int)response.StatusCode}）。");
                uri = new Uri(uri, destination);
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("下载重定向地址不受信任。");
            }
        }
        throw new InvalidDataException("下载重定向次数过多。");
    }

    internal byte[] VerifyManifest(byte[] manifest, byte[] signature, string file)
    {
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(_key);
        if (!verifier.VerifyData(manifest, Convert.FromBase64String(Encoding.ASCII.GetString(signature)), HashAlgorithmName.SHA256))
            throw new CryptographicException("更新清单签名未通过验证。");
        string[] matches = Encoding.UTF8.GetString(manifest).Split('\n', StringSplitOptions.TrimEntries)
            .Where(s => s.Length == file.Length + 66 && s[64..] == "  " + file).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("签名清单缺少唯一匹配的版本文件。");
        return Convert.FromHexString(matches[0][..64]);
    }

    public async Task<string> DownloadAsync(ReleaseInfo release, bool portable, string folder,
        IProgress<long>? progress, CancellationToken ct)
    {
        if (!Stable(release.Tag) || !release.CanDownload(portable))
            throw new InvalidDataException("该版本缺少对应文件或签名。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        string file = release.FileName(portable);
        using var manifestResponse = await GetAsset(release.Tag, "SHA256SUMS", token).ConfigureAwait(false);
        byte[] manifest = await Small(manifestResponse, 8192, token).ConfigureAwait(false);
        using var signatureResponse = await GetAsset(release.Tag, "SHA256SUMS.sig", token).ConfigureAwait(false);
        var wanted = VerifyManifest(manifest, await Small(signatureResponse, 512, token).ConfigureAwait(false), file);
        using var response = await GetAsset(release.Tag, file, token).ConfigureAwait(false);
        Directory.CreateDirectory(folder);
        string final = Path.Combine(folder, file);
        string temp = final + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                await CopyLimited(response, output, MaxPackage, progress, token).ConfigureAwait(false);
                output.Position = 0;
                byte[] actual = await SHA256.HashDataAsync(output, token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(actual, wanted))
                    throw new CryptographicException("下载文件与签名清单不符。");
            }
            // Preserve the Windows internet zone for downloaded installers.
            if (OperatingSystem.IsWindows())
                await File.WriteAllTextAsync(temp + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, final, true);
            return final;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
