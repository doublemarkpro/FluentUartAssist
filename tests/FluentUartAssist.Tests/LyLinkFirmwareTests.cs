using FluentUartAssist.Core;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkFirmwareTests
{
    static readonly byte[] Sample = [0xE9, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 9, .. new byte[256]];
    static object Row(string v = "1.4.97", string path = "/firmware/ly-link-v1.bin") => new
    {
        version = v, product = "LY-Link", date = "2027-01-02", url = path,
        sha256 = Convert.ToHexString(SHA256.HashData(Sample)).ToLowerInvariant(), notes = new[] { "发布说明" }
    };

    static LyLinkFirmware Parse(params object[] rows) =>
        LyLinkFirmware.Parse(JsonSerializer.SerializeToUtf8Bytes(new { releases = rows }));

    [Fact]
    public void SelectNewestForSupportedHardwareOnly()
    {
        var item = Parse(Row("1.5.0"), Row(), Row("3.1.2", "/firmware/other.bin"));
        Assert.Equal(new Version(1, 5, 0), item.Version);
        Assert.Equal(new Version(1, 4, 97), LyLinkFirmware.ParseVersion("v1.4.97"));
        Assert.Throws<InvalidDataException>(() => Parse(Row(), Row()));
        Assert.Throws<InvalidDataException>(() => Parse(Row("1.4.98-beta")));
        Assert.Throws<InvalidDataException>(() => Parse(Row("1.4.98", "https://other.invalid/firmware/ly-link-v1.bin")));
        Assert.Throws<InvalidDataException>(() => Parse());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(232)]
    public void RejectWrongImageAndBitErrors(int position)
    {
        var item = Parse(Row());
        item.Validate(Sample);
        var copy = Sample.ToArray(); copy[position] ^= 0x80;
        Assert.Throws<InvalidDataException>(() => item.Validate(copy));
        Assert.Throws<InvalidDataException>(() => item.Validate(Sample[..10]));
        Assert.Throws<InvalidDataException>(() => item.Validate(new byte[LyLinkFirmware.MaxSize + 1]));
    }
}
