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
