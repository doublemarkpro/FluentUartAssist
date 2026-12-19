using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class UpdateTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }

    [Theory]
    [InlineData("moved", false)]
    [InlineData("moved", true)]
    [InlineData("ignored", false)]
    [InlineData("wrong-range", false)]
    [InlineData("corrupt", true)]
    [InlineData("bad-index", false)]
    [InlineData("cancel", false)]
    public async Task IncrementalDownloadVerifiesTheWholeFileAndFallsBack(string mode, bool portable)
    {
        const int size = 65536;
        byte[] package = new byte[size * 3 + 200];
        new Random(13).NextBytes(package);
        // Both the first and the final block moved. Two consecutive changes require just one request.
        byte[] basis = [.. package[(size * 3)..], .. package[..size]];
        var folder = Directory.CreateTempSubdirectory("fluentuart-");
        var release = new ReleaseInfo("v9.0.0", "", ["SHA256SUMS.sig", "SHA256SUMS"]);
        string name = release.FileName(portable);
        release.Assets.Add(name);
        var current = typeof(UpdateService).Assembly.GetName().Version!.ToString(3);
        string cache = Path.Combine(folder.FullName, name.Replace("9.0.0", current));
        await File.WriteAllBytesAsync(cache, basis);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cancel = new CancellationTokenSource();
        var index = package.Chunk(size).SelectMany(b => b.Take(16).Concat(SHA256.HashData(b))).ToArray();
        string map = mode == "bad-index" ? "!" : Convert.ToBase64String(index);
        var sums = Encoding.ASCII.GetBytes($"{Convert.ToHexString(SHA256.HashData(package))}  {name}\n" +
            $"# blocks-v1 {name} {package.Length} {size} {map}\n");
        var signature = key.SignData(sums, HashAlgorithmName.SHA256);
        int partial = 0, full = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            string file = request.RequestUri!.Segments.Last();
            if (file == "SHA256SUMS") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(sums) };
            if (file == "SHA256SUMS.sig") return new(HttpStatusCode.OK) { Content = new StringContent(Convert.ToBase64String(signature)) };
            Assert.Equal(name, file);
            if (request.Headers.Range == null)
            {
                full++;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(package) };
            }
            var range = Assert.Single(request.Headers.Range.Ranges);
            Assert.Equal(size, range.From);
            Assert.Equal(size * 3 - 1, range.To);
            if (request.RequestUri.Host == "github.com")
                return new(HttpStatusCode.Found) { Headers = { Location = new($"https://release-assets.githubusercontent.com/{name}") } };
            partial++;
            if (mode == "cancel") cancel.Cancel();
            if (mode == "ignored") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(package) };
            var data = package[size..(size * 3)];
            if (mode == "corrupt") data[2] ^= 1;
            var content = new ByteArrayContent(data);
            content.Headers.ContentRange = new(mode == "wrong-range" ? 1 : size, size * 3 - 1, package.Length);
            return new(HttpStatusCode.PartialContent) { Content = content };
        }));
        try
        {
            var service = new UpdateService(client, key.ExportSubjectPublicKeyInfoPem());
            var task = service.DownloadVerifiedAsync(release, portable, folder.FullName, null, cancel.Token);
            if (mode == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
                Assert.Single(folder.GetFiles());
            }
            else
            {
                var result = await task;
                Assert.Equal(mode == "moved" ? basis.Length : 0, result.ReusedBytes);
                Assert.Equal(package, await File.ReadAllBytesAsync(result.FilePath));
            }
            Assert.Equal(mode == "bad-index" ? 0 : 1, partial);
            Assert.Equal(mode is "moved" or "cancel" ? 0 : 1, full);
            Assert.Equal(basis, await File.ReadAllBytesAsync(cache));
        }
        finally { folder.Delete(true); }
    }

    private static HttpResponseMessage Release(string tag, bool draft = false, bool prerelease = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease, body = "notes", assets = new[] { new { name = "bad.zip" } }
            }))
        };
        response.Headers.ETag = new("\"abc\"");
        return response;
    }

    [Theory]
    [InlineData("https://api.github.com/repos/doublemarkpro/FluentBench/releases/latest")]
    [InlineData("https://api.github.com/repositories/1497142194/releases/latest")]
    public async Task PinnedProjectCanMoveWithoutBreakingChecks(string destination)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (++calls == 1) return new(HttpStatusCode.MovedPermanently) { Headers = { Location = new(destination) } };
            Assert.Equal(destination, request.RequestUri!.AbsoluteUri);
            return Release("v2.0.1");
        }));
        var result = await new UpdateService(http, "").CheckAsync("2.0.0", new(), default);
        Assert.Equal(ReleaseState.Available, result.State);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task IgnoreUnrelatedApiRedirectAndFollowPinnedReleasePage()
    {
        string[] expected = [
            "https://api.github.com/repos/doublemarkpro/FluentUartAssist/releases/latest",
            "https://github.com/doublemarkpro/FluentUartAssist/releases/latest",
            "https://github.com/doublemarkpro/FluentBench/releases/latest"
        ];
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(expected[calls++], request.RequestUri!.AbsoluteUri);
            string to = calls == 1 ? "https://api.github.com/repos/other/FluentBench/releases/latest" :
                calls == 2 ? expected[2] : "https://github.com/doublemarkpro/FluentBench/releases/tag/v2.0.0";
            return new(HttpStatusCode.Found) { Headers = { Location = new(to) } };
        }));
        var result = await new UpdateService(http, "").CheckAsync("2.0.0", new(), default);
        Assert.Equal(ReleaseState.Current, result.State);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("1.1.0", "v1.10.0", ReleaseState.Available)]
    [InlineData("1.1.0-rc.2", "1.1.0", ReleaseState.Available)]
    [InlineData("1.1.0", "v1.0.99", ReleaseState.Current)]
    [InlineData("1.1.0", "v1.1.0", ReleaseState.Current)]
    public async Task StableVersionsCompareNumericallyAndRespectEtag(string current, string tag, ReleaseState expected)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal("https://api.github.com/repos/doublemarkpro/FluentUartAssist/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            if (++calls == 1) return Release(tag);
            Assert.Equal("\"abc\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return new(HttpStatusCode.NotModified);
        }));
        var service = new UpdateService(http, "");
        var result = await service.CheckAsync(current, new(), default);
        Assert.Equal(expected, result.State);
        Assert.False(result.Release!.CanDownload(true));
        Assert.Equal(expected, (await service.CheckAsync(current, result.Settings, default)).State);
    }

    [Theory]
    [InlineData(404, ReleaseState.Empty)]
    [InlineData(403, ReleaseState.Throttled)]
    [InlineData(429, ReleaseState.Throttled)]
    public async Task ApiUnavailableDoesNotImplyCurrent(int status, ReleaseState expected)
    {
        using var http = new HttpClient(new Handler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            return response;
        }));
        Assert.Equal(expected, (await new UpdateService(http, "").CheckAsync("1.1.0", new(), default)).State);
    }

    [Fact]
    public async Task IgnoreDraftsAndPreviewsRejectInvalidTagsAndFailedConnections()
    {
        var queue = new Queue<HttpResponseMessage>([Release("v2.0.0", draft: true),
            Release("v2.0.0-beta", prerelease: true), Release("v1.02.3"), Release("../unknown")]);
        using var http = new HttpClient(new Handler(_ => queue.Count > 0 ? queue.Dequeue() : throw new HttpRequestException("offline")));
        var service = new UpdateService(http, "");
        for (int i = 0; i < 2; i++) Assert.Equal(ReleaseState.Empty, (await service.CheckAsync("1.0.0", new(), default)).State);
        for (int i = 0; i < 2; i++) await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync("1.0.0", new(), default));
        await Assert.ThrowsAsync<HttpRequestException>(() => service.CheckAsync("1.0.0", new(), default));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task OfficialPageProvidesLatestTagWhenApiIsUnavailable(int status)
    {
        int calls = 0;
        var reset = DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds();
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                calls++;
                if (status == 0) throw new HttpRequestException("connection reset");
                var failed = new HttpResponseMessage((HttpStatusCode)status);
                failed.Headers.Add("X-RateLimit-Remaining", "0");
                failed.Headers.Add("X-RateLimit-Reset", reset.ToString());
                return failed;
            }
            Assert.Equal("https://github.com/doublemarkpro/FluentUartAssist/releases/latest", request.RequestUri.AbsoluteUri);
            return new(HttpStatusCode.Found) { Headers = { Location = new("/doublemarkpro/FluentUartAssist/releases/tag/v1.2.0", UriKind.Relative) } };
        }));
        var service = new UpdateService(client, "");
        var result = await service.CheckAsync("1.2.2", new(), default);
        Assert.True(result.FromPage);
        Assert.Equal(ReleaseState.Current, result.State);
        Assert.Equal("v1.2.0", result.Settings.LastTag);
        Assert.NotNull(result.Settings.LastSuccess);
        if (status is 403 or 429)
        {
            Assert.Equal(reset, result.Settings.ApiRetryAt!.Value.ToUnixTimeSeconds());
            Assert.True((await service.CheckAsync("1.2.2", result.Settings, default)).FromPage);
            Assert.Equal(1, calls);
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"draft\":\"false\"}")]
    public async Task BadApiCacheFallsBackAndClearsEtag(string cache)
    {
        using var client = new HttpClient(new Handler(request => request.RequestUri!.Host == "api.github.com"
            ? new(HttpStatusCode.NotModified)
            : new(HttpStatusCode.Found) { Headers = { Location = new("/doublemarkpro/FluentUartAssist/releases/tag/v1.2.2", UriKind.Relative) } }));
        var check = await new UpdateService(client, "").CheckAsync("1.2.2", new(Cache: cache, ETag: "\"old\""), default);
        Assert.True(check.FromPage);
        Assert.Null(check.Settings.ETag);
        Assert.Null(check.Settings.Cache);
    }

    [Fact]
    public async Task HonorRetryAfterAndPreserveLastSuccessWhenPageIsDown()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new UpdateSettings(LastSuccess: now.AddDays(-1), LastTag: "v1.1.0");
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host != "api.github.com") throw new HttpRequestException("offline");
            return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) } };
        }));
        var check = await new UpdateService(client, "").CheckAsync("1.2.2", settings, default);
        Assert.Equal(ReleaseState.Throttled, check.State);
        Assert.True(check.Settings.ApiRetryAt >= now.AddMinutes(2));
        Assert.Equal(settings.LastSuccess, check.Settings.LastSuccess);
        Assert.Null(check.Release);
    }

    [Fact]
    public async Task CancellationDoesNotStartAnotherRequest()
    {
        int calls = 0;
        using var cancel = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(_ =>
        {
            calls++;
            cancel.Cancel();
            return new(HttpStatusCode.TooManyRequests);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpdateService(client, "").CheckAsync("1.2.2", new(), cancel.Token));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("https://github.com/another/FluentUartAssist/releases/tag/v1.3.0")]
    [InlineData("https://example.com/doublemarkpro/FluentUartAssist/releases/tag/v1.3.0")]
    [InlineData("https://github.com/doublemarkpro/FluentUartAssist/releases/tag/v1.3.0-beta")]
    [InlineData("https://github.com/doublemarkpro/FluentUartAssist/releases/tag/v1.3.0?extra=1")]
    public async Task RejectUntrustedFallback(string link)
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.Found) { Headers = { Location = new(link) } }));
        var service = new UpdateService(client, "");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync("1.2.2",
            new(ApiRetryAt: DateTimeOffset.UtcNow.AddMinutes(2)), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FallbackDownloadsRequireMatchingSignedManifest(bool valid)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sums = Encoding.ASCII.GetBytes(new string('0', 64) + "  FluentUartAssist-1.3.0-win-x64.zip\n");
        var sig = key.SignData(sums, HashAlgorithmName.SHA256);
        if (!valid) sig[0] ^= 1;
        using var client = new HttpClient(new Handler(request => request.RequestUri!.Segments.Last() switch
        {
            "latest" => new(HttpStatusCode.Found) { Headers = { Location = new("https://github.com/doublemarkpro/FluentUartAssist/releases/tag/v1.3.0") } },
            "SHA256SUMS" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(sums) },
            "SHA256SUMS.sig" => new(HttpStatusCode.OK) { Content = new StringContent(Convert.ToBase64String(sig)) },
            _ => throw new InvalidOperationException()
        }));
        var check = await new UpdateService(client, key.ExportSubjectPublicKeyInfoPem()).CheckAsync("1.2.2",
            new(ApiRetryAt: DateTimeOffset.UtcNow.AddMinutes(1)), default);
        Assert.Equal(ReleaseState.Available, check.State);
        Assert.Equal(valid, check.Release!.CanDownload(true));
        Assert.False(check.Release.CanDownload(false));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 2)]
    [InlineData(HttpStatusCode.BadGateway, 2)]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    public async Task FallbackRetriesTemporaryManifestErrorsOnly(HttpStatusCode status, int expected)
    {
        int attempts = 0;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sums = Encoding.ASCII.GetBytes(new string('0', 64) + "  FluentUartAssist-1.2.7-win-x64.zip\n");
        var sig = key.SignData(sums, HashAlgorithmName.SHA256);
        using var client = new HttpClient(new Handler(request => request.RequestUri!.Segments.Last() switch
        {
            "latest" => new(HttpStatusCode.Found) { Headers = { Location = new("https://github.com/doublemarkpro/FluentUartAssist/releases/tag/v1.2.7") } },
            "SHA256SUMS" when ++attempts == 1 => new(status),
            "SHA256SUMS" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(sums) },
            "SHA256SUMS.sig" => new(HttpStatusCode.OK) { Content = new StringContent(Convert.ToBase64String(sig)) },
            _ => throw new InvalidOperationException()
        }));
        var check = await new UpdateService(client, key.ExportSubjectPublicKeyInfoPem()).CheckAsync("1.2.6",
            new(ApiRetryAt: DateTimeOffset.UtcNow.AddMinutes(1)), default);
        Assert.Equal(expected, attempts);
        Assert.Equal(expected == 2, check.Release!.CanDownload(true));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("cancelled")]
    [InlineData("portable")]
    [InlineData("missing")]
    [InlineData("modified")]
    [InlineData("other-tag")]
    [InlineData("same-version")]
    [InlineData("older")]
    [InlineData("rc")]
    public async Task InstallerUsesPreviouslySignedHashAndRechecksFileBeforeLaunch(string scenario)
    {
        var folder = Directory.CreateTempSubdirectory("fua-install-");
        bool portable = scenario == "portable";
        var release = new ReleaseInfo("v1.4.2", "", ["SHA256SUMS.sig", "SHA256SUMS"]);
        var name = release.FileName(portable);
        release.Assets.Add(name);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] bytes = "signed fixture"u8.ToArray();
        byte[] sums = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes)) + "  " + name + "\n");
        var sig = Convert.ToBase64String(key.SignData(sums, HashAlgorithmName.SHA256));
        using var client = new HttpClient(new Handler(req => new(HttpStatusCode.OK)
        {
            Content = req.RequestUri!.Segments.Last() switch
            {
                "SHA256SUMS" => new ByteArrayContent(sums),
                "SHA256SUMS.sig" => new StringContent(sig),
                _ => new ByteArrayContent(bytes)
            }
        }));
        var service = new UpdateService(client, key.ExportSubjectPublicKeyInfoPem());
        try
        {
            var file = await service.DownloadVerifiedAsync(release, portable, folder.FullName, null, CancellationToken.None);
            Assert.True(file.Matches(release, portable));
            Assert.False(file.Matches(release, !portable));
            if (scenario == "missing") File.Delete(file.FilePath);
            if (scenario == "modified") await File.WriteAllBytesAsync(file.FilePath, "altered binary"u8.ToArray());
            if (scenario == "other-tag") release = release with { Tag = "v1.4.3" };
            string current = scenario switch { "same-version" => "1.4.2", "older" => "1.5.0", "rc" => "1.4.2-rc.1", _ => "1.4.1" };
            Task<FileStream> Open() => file.LockInstallerAsync(release, current, new CancellationToken(scenario == "cancelled"));
            switch (scenario)
            {
                case "valid" or "rc":
                    using (var handle = await Open())
                    {
                        Assert.Equal(file.FilePath, handle.Name);
                        if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.WriteAllText(file.FilePath, "overwrite"));
                    }
                    break;
                case "cancelled": await Assert.ThrowsAnyAsync<OperationCanceledException>(Open); break;
                case "missing": await Assert.ThrowsAsync<FileNotFoundException>(Open); break;
                case "modified": await Assert.ThrowsAsync<CryptographicException>(Open); break;
                default: await Assert.ThrowsAsync<InvalidDataException>(Open); break;
            }
        }
        finally
        {
            File.Delete(Path.Combine(folder.FullName, name));
            folder.Delete();
        }
    }

    [Fact]
    public void StartupCheckRequiresOptInAndWaitsOneDay()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(new UpdateSettings().Due(now));
        Assert.True(new UpdateSettings(true).Due(now));
        Assert.False(new UpdateSettings(true, now.AddHours(-23)).Due(now));
        Assert.True(new UpdateSettings(true, now.AddHours(-24)).Due(now));
        Assert.NotNull(new UpdateService());
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("ok", false)]
    [InlineData("corrupt", true)]
    [InlineData("wrong-key", false)]
    [InlineData("truncated", false)]
    [InlineData("redirect", true)]
    [InlineData("cancel", false)]
    [InlineData("wrong-name", true)]
    public async Task DownloadChecksBothSignaturesAndBytesAndCleansUp(string mode, bool portable)
    {
        string folder = Directory.CreateTempSubdirectory("fluentuart-").FullName;
        var release = new ReleaseInfo("v1.2.3", "", ["SHA256SUMS.sig", "SHA256SUMS"]);
        string name = release.FileName(portable);
        release.Assets.Add(name);
        var target = Path.Combine(folder, name);
        await File.WriteAllTextAsync(target, "previous");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] payload = "new content"u8.ToArray();
        byte[] manifest = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(payload)) +
            "  " + (mode == "wrong-name" ? "other" : name) + "\n");
        var signer = mode == "wrong-key" ? other : key;
        var signature = Convert.ToBase64String(signer.SignData(manifest, HashAlgorithmName.SHA256));
        int payloadRequests = 0;
        using var cts = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(request =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("github.com", uri.Host);
            if (uri.Segments[^1] == "SHA256SUMS") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(manifest) };
            if (uri.Segments[^1] == "SHA256SUMS.sig") return new(HttpStatusCode.OK) { Content = new StringContent(signature) };
            Assert.Equal(name, uri.Segments[^1]);
            payloadRequests++;
            if (mode == "redirect") return new(HttpStatusCode.Found) { Headers = { Location = new("https://example.org/file") } };
            if (mode == "cancel") cts.Cancel();
            var bytes = new ByteArrayContent(mode == "corrupt" ? "broken"u8.ToArray() : payload);
            if (mode == "truncated") bytes.Headers.ContentLength = 100;
            return new(HttpStatusCode.OK) { Content = bytes };
        }));
        var service = new UpdateService(http, key.ExportSubjectPublicKeyInfoPem());
        try
        {
            Task<string> Download() => service.DownloadAsync(release, portable, folder, null, cts.Token);
            if (mode == "ok") Assert.Equal(target, await Download());
            else if (mode is "wrong-key" or "corrupt") await Assert.ThrowsAsync<CryptographicException>(Download);
            else if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Download);
            else await Assert.ThrowsAsync<InvalidDataException>(Download);
            Assert.Equal(mode == "ok" ? "new content" : "previous", await File.ReadAllTextAsync(target));
            Assert.Equal(mode is "wrong-key" or "wrong-name" ? 0 : 1, payloadRequests);
            Assert.Single(Directory.GetFiles(folder));
        }
        finally
        {
            File.Delete(target);
            Directory.Delete(folder);
        }
    }
}
