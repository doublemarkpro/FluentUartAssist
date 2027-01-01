using FluentUartAssist.Core;
using Xunit;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FluentUartAssist.Tests;

public class LyLinkJobTests
{
    const int Start = 0x8000000;
    // Synthetic metadata only. No executable or vendor firmware is part of the test.
    static byte[] Fixture(Action<byte[]>? mutate = null)
    {
        byte[] data = new byte[144 + 64 + 8];
        void Put(int pos, uint value) => WriteUInt32LittleEndian(data.AsSpan(pos), value);
        "LYJ1"u8.CopyTo(data);
        Put(4, 0x10003); Put(8, (uint)data.Length); Put(16, 64); Put(20, 0xc09);
        "Test"u8.CopyTo(data.AsSpan(24)); "Demo"u8.CopyTo(data.AsSpan(48));
        Put(80, Start); Put(84, 8);
        "2AYL"u8.CopyTo(data.AsSpan(144)); Put(192, Start); Put(196, 512 * 1024);
        Put(208, 0xDEADBEEF); Put(212, uint.MaxValue);
        mutate?.Invoke(data);
        uint crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xedb88320 : crc >> 1;
        }
        Put(12, ~crc);
        return data;
    }

    [Fact]
    public void DualSerialAndDiscontinuousRegionsRoundTrip()
    {
        var plain = LyLinkJob.Parse(Fixture());
        Assert.Equal(Fixture(), plain.Export());
        var job = plain with
        {
            Name = "量产", RunLimit = 100, A = new(Start + 4, 1, 1), B = new(Start + 100, 20260001, 0),
            Regions = [new(Start + 888, [1, 2, 3]), .. plain.Regions]
        };
        var bytes = job.Export();
        var result = LyLinkJob.Parse(bytes);
        Assert.True(result.CanDeploy);
        Assert.Equal(job.Summary, result.Summary);
        Assert.Equal(bytes, result.Export());
        Assert.Equal(0xD09u, ReadUInt32LittleEndian(bytes.AsSpan(20)));
        Assert.Equal(1u, ReadUInt32LittleEndian(bytes.AsSpan(140)));
        Assert.Equal(20260001u, ReadUInt32LittleEndian(bytes.AsSpan(132)));
    }

    [Theory]
    [InlineData(20, 0x49)]
    [InlineData(20, 0)]
    [InlineData(140, 2)]
    [InlineData(88, 1)]
    [InlineData(117, 1)]
    public void UnknownOrAutomaticOptionsRemainReadOnly(int pos, int value)
    {
        var job = LyLinkJob.Parse(Fixture(b => b[pos] = (byte)value));
        Assert.False(job.CanDeploy);
        Assert.Throws<InvalidDataException>(() => job.Export());
    }

    [Fact]
    public void ValidateChecksumGeometryAndSnBeforeSaving()
    {
        var broken = Fixture(); broken[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => LyLinkJob.Parse(broken));
        foreach (var position in new[] { 0, 4, 6, 8, 16, 83, 84, 144, 198 })
            Assert.Throws<InvalidDataException>(() => LyLinkJob.Parse(Fixture(b => b[position] = 0)));
        var job = LyLinkJob.Parse(Fixture());
        foreach (var invalid in new LyLinkJob[] {
            job with { Name = new string('一', 11) },
            job with { Regions = [.. job.Regions, new(Start + 7, [0])] },
            job with { Regions = [new(Start + 524287, [1, 2])] },
            job with { A = new(Start, 1, 0) },
            job with { A = new(Start + 5, 1, 1) },
            job with { A = new(Start + 4, 1, 1), B = new(Start + 4, 0, 0) },
            job with { RunLimit = 2, A = new(Start + 4, uint.MaxValue, 1) } })
        {
            Assert.False(invalid.CanDeploy);
            Assert.Throws<InvalidDataException>(() => invalid.Export());
        }
    }

    [Theory]
    [InlineData("STM32F103RC", "STM32F10x_512")]
    [InlineData("STM32F407VE", "STM32F4xx_512")]
    public void FamilyCandidatesAreNotExactCapacityClaims(string query, string algorithm)
    {
        Assert.True(LyLinkAlgorithmCatalog.Count >= 3813);
        var matches = LyLinkAlgorithmCatalog.Search(query, out bool family);
        Assert.True(family);
        Assert.Contains(matches, r => r.Id == algorithm && r.Address == Start);
    }
}
