using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public enum ReleaseState { Empty, Current, Available, Throttled }
public sealed record UpdateSettings(bool Automatic = false, DateTimeOffset? LastAttempt = null,
    string? ETag = null, string? Cache = null, DateTimeOffset? ApiRetryAt = null,
    DateTimeOffset? LastSuccess = null, string? LastTag = null)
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
    public bool IsNewerThan(string local)
    {
        int comparison = System.Version.Parse(Version).CompareTo(System.Version.Parse(local.Split('-')[0]));
        return comparison > 0 || comparison == 0 && local.Contains('-');
    }
    public string FileName(bool portable) => $"FluentUartAssist-{Version}-win-x64" + (portable ? ".zip" : "-setup.exe");
    public bool CanDownload(bool portable) => Assets.Contains(FileName(portable)) &&
        Assets.Contains("SHA256SUMS") && Assets.Contains("SHA256SUMS.sig");
}

public sealed record ReleaseCheck(ReleaseState State, UpdateSettings Settings, ReleaseInfo? Release = null, bool FromPage = false);

public sealed class VerifiedDownload
{
    public string FilePath { get; }
    public bool Portable { get; }
    public long ReusedBytes { get; }
    private readonly string _tag;
    private readonly byte[] _expected;

    internal VerifiedDownload(string path, string tag, bool portable, byte[] expected, long reusedBytes = 0)
    {
        FilePath = Path.GetFullPath(path);
        _tag = tag;
        Portable = portable;
        _expected = expected;
        ReusedBytes = reusedBytes;
    }

    public bool Matches(ReleaseInfo release, bool portable) => portable == Portable && release.Tag == _tag &&
        release.CanDownload(portable) && Path.GetFileName(FilePath) == release.FileName(portable);

    // The caller holds the read handle through ShellExecute. Never launch a path from settings or a release URL.
    public async Task<FileStream> LockInstallerAsync(ReleaseInfo release, string current, CancellationToken ct)
    {
        if (Portable || !Matches(release, false) || !release.IsNewerThan(current))
            throw new InvalidDataException("安装包与目标版本不符，请重新检查更新。");
        ct.ThrowIfCancellationRequested();
        var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        try
        {
            if (stream.Length is <= 0 or > UpdateService.MaxPackage ||
                !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false), _expected))
                throw new CryptographicException("安装包已改变，请重新下载。");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}

public sealed class UpdateService
{
    private const string Repo = "doublemarkpro/FluentUartAssist";
    private const string FutureRepo = "doublemarkpro/FluentBench";
    private const string Endpoint = "https://api.github.com/repos/" + Repo + "/releases/latest";
    private const string FutureApi = "https://api.github.com/repos/" + FutureRepo + "/releases/latest";
    private const string ProjectApi = "https://api.github.com/repositories/1497142194/releases/latest";
    private const string FuturePage = "https://github.com/" + FutureRepo + "/releases/latest";
    private string _assetRepo = Repo;
    internal const int MaxPackage = 512 * 1024 * 1024;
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
        request.Headers.UserAgent.ParseAdd("FluentBench/" + typeof(UpdateService).Assembly.GetName().Version!.ToString(3));
        return request;
    }

    public async Task<ReleaseCheck> CheckAsync(string local, UpdateSettings settings, CancellationToken ct)
    {
        var next = settings with { LastAttempt = DateTimeOffset.UtcNow };
        ct.ThrowIfCancellationRequested();
        if (next.ApiRetryAt <= DateTimeOffset.UtcNow || next.ApiRetryAt == null)
        {
            next = next with { ApiRetryAt = null };
            try
            {
                var check = await CheckApi(local, next, ct).ConfigureAwait(false);
                if (check.State != ReleaseState.Throttled) return check;
                next = check.Settings;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                // The public release permalink is independent of the REST API.
                if (ex is JsonException) next = next with { Cache = null, ETag = null };
            }
        }

        ct.ThrowIfCancellationRequested();
        try { return await CheckPage(local, next, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && next.ApiRetryAt != null &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return new(ReleaseState.Throttled, next);
        }
    }

    private static DateTimeOffset RetryAt(HttpResponseMessage response)
    {
        var now = DateTimeOffset.UtcNow;
        var hint = response.Headers.RetryAfter;
        DateTimeOffset? at = hint?.Date;
        if (hint?.Delta is { } delay && delay <= TimeSpan.FromDays(7)) at = now + delay;
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), out long epoch) && epoch is > 0 and <= 253402300799)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
            if (at == null || at < reset) at = reset;
        }
        return at > now ? at.Value : now.AddMinutes(1);
    }

    // Accept a repository rename only via a pinned GitHub destination. Asset
    // verification still uses the embedded public key and the old package names.
    private async Task<HttpResponseMessage> Latest(HttpRequestMessage request, bool api, CancellationToken ct)
    {
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location)
            return response;
        string destination = new Uri(request.RequestUri!, location).AbsoluteUri;
        if (api ? destination is not (FutureApi or ProjectApi) : destination != FuturePage) return response;
        response.Dispose();
        using var migrated = Request(new Uri(destination));
        if (api) migrated.Headers.Accept.ParseAdd("application/vnd.github+json");
        else migrated.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (destination != ProjectApi) _assetRepo = FutureRepo;
        return await _client.SendAsync(migrated, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private async Task<ReleaseCheck> CheckApi(string local, UpdateSettings settings, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        using var request = Request(new Uri(Endpoint));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (settings.Cache != null && EntityTagHeaderValue.TryParse(settings.ETag, out var etag))
            request.Headers.IfNoneMatch.Add(etag);
        var next = settings;
        using var response = await Latest(request, true, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new(ReleaseState.Empty, next with { ETag = null, Cache = null });
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter != null ||
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var left) && left.Contains("0")))
            return new(ReleaseState.Throttled, next with { ApiRetryAt = RetryAt(response) });
        string json;
        if (response.StatusCode == HttpStatusCode.NotModified)
            json = settings.Cache ?? throw new InvalidDataException("缺少版本缓存，请重试。");
        else
        {
            response.EnsureSuccessStatusCode();
            json = Encoding.UTF8.GetString(await Small(response, 256 * 1024, token).ConfigureAwait(false));
            next = next with { ETag = response.Headers.ETag?.ToString(), Cache = json };
        }
        try { return ReadRelease(local, next, json); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new JsonException("GitHub 版本数据缺少必要字段或类型不正确。", ex);
        }
    }

    private static ReleaseCheck ReadRelease(string local, UpdateSettings next, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            return new(ReleaseState.Empty, next);
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Stable(tag)) throw new InvalidDataException("无法识别 GitHub 正式版本号。");
        var release = new ReleaseInfo(tag, root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            root.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("name").GetString() ?? "").ToHashSet(StringComparer.Ordinal));
        return Result(local, release, next, false);
    }

    // Only accept the exact repository's stable-tag redirect, never scrape arbitrary page links.
    private async Task<ReleaseCheck> CheckPage(string local, UpdateSettings settings, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var latest = new Uri($"https://github.com/{Repo}/releases/latest");
        using var request = Request(latest);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await Latest(request, false, token).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) || response.Headers.Location is not { } location)
            throw new HttpRequestException($"GitHub 发布页没有返回版本链接（HTTP {(int)response.StatusCode}）。", null, response.StatusCode);
        string prefix = $"https://github.com/{Repo}/releases/tag/";
        string destination = new Uri(latest, location).AbsoluteUri;
        string renamed = $"https://github.com/{FutureRepo}/releases/tag/";
        if (destination.StartsWith(renamed, StringComparison.Ordinal)) prefix = renamed;
        if (!destination.StartsWith(prefix, StringComparison.Ordinal) || !Stable(destination[prefix.Length..]))
            throw new InvalidDataException("GitHub 发布页未指向本项目的正式版。");
        _assetRepo = prefix == renamed ? FutureRepo : Repo;
        var info = new ReleaseInfo(destination[prefix.Length..], "", new(StringComparer.Ordinal));
        var result = Result(local, info, settings, true);
        if (result.State != ReleaseState.Available) return result;

        // Enable downloads only for packages found in the signed manifest for this exact tag.
        try
        {
            byte[] manifest = await ReadPageAsset(info.Tag, "SHA256SUMS", 8192, token).ConfigureAwait(false);
            byte[] sig = await ReadPageAsset(info.Tag, "SHA256SUMS.sig", 512, token).ConfigureAwait(false);
            foreach (bool portable in new[] { false, true })
            {
                string name = info.FileName(portable);
                try
                {
                    if (VerifyManifest(manifest, sig, name).Length == 32)
                        info.Assets.UnionWith(["SHA256SUMS", "SHA256SUMS.sig", name]);
                }
                catch (InvalidDataException) { }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
            or OperationCanceledException or CryptographicException or FormatException or InvalidDataException)
        {
            // The tag is usable, but leave download disabled until the manifest can be verified.
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    // A release tag can become visible before a mirror serves both signed-manifest files.
    // Retry only the small metadata fetch, under the page's existing deadline.
    private async Task<byte[]> ReadPageAsset(string tag, string name, int limit, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var asset = await GetAsset(tag, name, token).ConfigureAwait(false);
                return await Small(asset, limit, token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < 2 && ex.StatusCode is null or
                HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                await Task.Delay(400 << attempt, token).ConfigureAwait(false);
            }
        }
    }

    private static ReleaseCheck Result(string local, ReleaseInfo release, UpdateSettings next, bool page)
    {
        return new(release.IsNewerThan(local) ? ReleaseState.Available : ReleaseState.Current,
            next with { LastSuccess = DateTimeOffset.UtcNow, LastTag = release.Tag }, release, page);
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
    private async Task<HttpResponseMessage> GetAsset(string tag, string name, CancellationToken token, RangeHeaderValue? range = null)
    {
        var uri = new Uri($"https://github.com/{_assetRepo}/releases/download/{tag}/{name}");
        for (int hop = 0; hop < 4; hop++)
        {
            using var request = Request(uri);
            request.Headers.Range = range;
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK || range != null && response.StatusCode == HttpStatusCode.PartialContent)
                return response;
            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } destination)
                    throw new HttpRequestException($"GitHub 下载失败（HTTP {(int)response.StatusCode}）。", null, response.StatusCode);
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

    private static async Task<bool> MatchesAsync(FileStream output, byte[] wanted, CancellationToken token)
    {
        output.Position = 0;
        byte[] actual = await SHA256.HashDataAsync(output, token).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(actual, wanted);
    }

    // The cache is only a source of bytes. Never edit a running installation or trust
    // the cached file's name, version or contents. Zero requests a clean full download.
    private async Task<long> TryReuseAsync(UpdateBlocks map, string previous, string tag, string file,
        byte[] wanted, FileStream output, IProgress<long>? progress, CancellationToken token)
    {
        try
        {
            if (!File.Exists(previous)) return 0;
            await using var cache = new FileStream(previous, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (cache.Length is <= 0 or > UpdateBlocks.MaxBasis) return 0;
            var basis = new byte[(int)cache.Length];
            await cache.ReadExactlyAsync(basis, token).ConfigureAwait(false);
            var plan = await Task.Run(() => map.Plan(basis, token), token).ConfigureAwait(false);
            long reused = plan.Where(p => p.Source >= 0).Sum(p => p.Count);
            if (reused < map.Length / 5 || plan.Count(p => p.Source < 0) > 8) return 0;

            long downloaded = 0;
            foreach (var part in plan)
            {
                token.ThrowIfCancellationRequested();
                if (part.Source >= 0)
                {
                    await output.WriteAsync(basis.AsMemory(part.Source, part.Count), token).ConfigureAwait(false);
                    continue;
                }
                long end = part.Target + part.Count - 1;
                using var response = await GetAsset(tag, file, token, new RangeHeaderValue(part.Target, end)).ConfigureAwait(false);
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
                    range.From != part.Target || range.To != end || range.Length != map.Length) return 0;
                await CopyLimited(response, output, part.Count, null, token).ConfigureAwait(false);
                if (output.Position != end + 1) return 0;
                downloaded += part.Count;
                progress?.Report(downloaded);
            }
            return await MatchesAsync(output, wanted, token).ConfigureAwait(false) ? reused : 0;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException)
        {
            return 0;
        }
    }

    public async Task<string> DownloadAsync(ReleaseInfo release, bool portable, string folder,
        IProgress<long>? progress, CancellationToken ct) =>
        (await DownloadVerifiedAsync(release, portable, folder, progress, ct).ConfigureAwait(false)).FilePath;

    public async Task<VerifiedDownload> DownloadVerifiedAsync(ReleaseInfo release, bool portable, string folder,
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
        var map = UpdateBlocks.Read(manifest, file);
        string current = typeof(UpdateService).Assembly.GetName().Version!.ToString(3);
        string previous = Path.Combine(folder, new ReleaseInfo("v" + current, "", []).FileName(portable));
        long reused = 0;
        Directory.CreateDirectory(folder);
        string final = Path.Combine(folder, file);
        string temp = final + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                if (map != null && release.IsNewerThan(current))
                    reused = await TryReuseAsync(map, previous, release.Tag, file, wanted, output, progress, token).ConfigureAwait(false);
                if (reused == 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.SetLength(0);
                    output.Position = 0;
                    using var response = await GetAsset(release.Tag, file, token).ConfigureAwait(false);
                    await CopyLimited(response, output, MaxPackage, progress, token).ConfigureAwait(false);
                    if (!await MatchesAsync(output, wanted, token).ConfigureAwait(false))
                        throw new CryptographicException("下载文件与签名清单不符。");
                }
            }
            // Preserve the Windows internet zone for downloaded installers.
            if (OperatingSystem.IsWindows())
                await File.WriteAllTextAsync(temp + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, final, true);
            return new(final, release.Tag, portable, wanted, reused);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
