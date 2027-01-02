using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentUartAssist.Core;

/// <summary>Read-only inspection of the publisher's catalog and ESP32-S3 images. No serial or flash writes.</summary>
public sealed record LyLinkFirmware(Version Version, string Date, string Sha256, string[] Notes)
{
    public const int MaxSize = 0x1C0000;
    const string Root = "https://link.lyiot.cn";
    const string FirmwarePath = "/firmware/ly-link-v1.bin";
    static readonly HttpClient Web = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(15) };

    public static Version? ParseVersion(string value)
    {
        value = value.Trim().TrimStart('v', 'V');
        return System.Version.TryParse(value, out var v) && v.Build >= 0 && v.Revision < 0 && v.ToString() == value ? v : null;
    }

    public static LyLinkFirmware Parse(byte[] json)
    {
        if (json.Length > 256 * 1024) throw new InvalidDataException("固件目录超出大小限制。");
        try
        {
            using var doc = JsonDocument.Parse(json, new() { MaxDepth = 10 });
            var rows = new List<LyLinkFirmware>();
            foreach (var row in doc.RootElement.GetProperty("releases").EnumerateArray())
            {
                if (row.GetProperty("product").GetString() != "LY-Link" || row.GetProperty("url").GetString() != FirmwarePath) continue;
                var v = ParseVersion(row.GetProperty("version").GetString() ?? "");
                var hash = row.GetProperty("sha256").GetString();
                if (v == null || hash?.Length != 64 || !hash.All(Uri.IsHexDigit))
                    throw new InvalidDataException("官网版本号或 SHA-256 格式错误。");
                var date = row.GetProperty("date").GetString() ?? "";
                var notes = row.GetProperty("notes").EnumerateArray().Select(n => n.GetString() ?? "").Take(16).ToArray();
                if (date.Length > 20 || notes.Any(n => n.Length > 2048) || rows.Any(r => r.Version == v))
                    throw new InvalidDataException("固件目录存在重复版本或异常字段。");
                rows.Add(new(v, date, hash.ToUpperInvariant(), notes));
            }
            return rows.MaxBy(r => r.Version) ?? throw new InvalidDataException("未找到受支持的 LY-Link 版本。");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        { throw new InvalidDataException("固件目录无法解析。", e); }
    }

    static async Task<byte[]> Fetch(string path, int limit, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await Web.GetAsync(Root + path, HttpCompletionOption.ResponseHeadersRead, stop.Token);
        if (response.StatusCode != HttpStatusCode.OK) throw new IOException($"官网返回 HTTP {(int)response.StatusCode}。");
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("下载文件过大。");
        using var stream = await response.Content.ReadAsStreamAsync(stop.Token);
        using var bytes = new MemoryStream();
        byte[] block = new byte[16384];
        while (await stream.ReadAsync(block, stop.Token) is int n && n > 0)
        {
            if (bytes.Length + n > limit) throw new InvalidDataException("下载文件过大。");
            bytes.Write(block, 0, n);
        }
        return bytes.ToArray();
    }

    public static async Task<LyLinkFirmware> Latest(CancellationToken stop) =>
        Parse(await Fetch("/firmware/manifest.json", 256 * 1024, stop));

    public async Task<byte[]> VerifiedImage(CancellationToken stop)
    {
        var bytes = await Fetch(FirmwarePath, MaxSize, stop);
        Validate(bytes);
        return bytes;
    }

    public void Validate(byte[] bytes)
    {
        if (bytes.Length is < 32 or > MaxSize || bytes[0] != 0xE9 || bytes[1] is 0 or > 16 || bytes[12] != 9 || bytes[13] != 0)
            throw new InvalidDataException("镜像长度、段数或 ESP32-S3 标识不符合预期。");
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("镜像与选定官网版本的 SHA-256 不一致。请重新检查更新。");
    }
}
