using System.Buffers.Binary;
using System.Diagnostics;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkSwdTests
{
    private const uint Ram = 0x20000000, Flash = 0x08000000;
    private const int Frequency = 500000;
    private static readonly LyLinkTargetInfo Target = new("STM32F103C8", 0x1ba01477, 0x411fc231, Ram, 20 * 1024);

    // Only the expected debug-port configuration, AP address setup and reads are accepted.
    // A DRW write, reset, halt or access to an unmodelled region must fail the test immediately.
    private sealed class Probe(int packetSize = 512)
    {
        private readonly Dictionary<uint, byte> _memory = [];
        private uint? _address;
        public readonly List<(uint Address, int Bytes)> Reads = [];
        public uint DpId = Target.DpId, CpuId = Target.CpuId;
        public bool Ready = true;
        public int Connections, Disconnects, StatusReads;
        public Action? OnRead;

        public void Set(uint address, byte[] data)
        {
            foreach (byte value in data) _memory[address++] = value;
        }

        private byte[] Read(uint address, int count)
        {
            Assert.Equal(0u, address & 3);
            Assert.InRange(count, 4, packetSize - 4);
            Assert.True((address & 1023) + count <= 1024, "Read crossed an AP auto-increment boundary");
            if (address == 0xe000ed00 && count == 4) return BitConverter.GetBytes(CpuId);
            Assert.True(Target.ContainsRam(address, count) || address >= Flash && (ulong)address + (uint)count <= 0x08200000,
                $"Unexpected address 0x{address:X8}");
            Reads.Add((address, count));
            OnRead?.Invoke();
            var bytes = new byte[count];
            for (int i = 0; i < count; i++) bytes[i] = _memory.GetValueOrDefault(address + (uint)i);
            return bytes;
        }

        public byte[] Exchange(byte[] request)
        {
            Assert.InRange(request.Length, 1, packetSize);
            switch (request)
            {
                case [2, 1]:
                    Connections++;
                    return [2, 1];
                case [3]:
                    Disconnects++;
                    return [3, 0];
                case [0x11, _, _, _, _]:
                    Assert.Equal(Frequency, BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(1)));
                    return [0x11, 0];
                case [4, 0, 100, 0, 0, 0]:
                case [0x13, 0]:
                case [0x12, 56, 255, 255, 255, 255, 255, 255, 255]:
                case [0x12, 16, 0x9e, 0xe7]:
                case [0x12, 8, 0]:
                case [8, 0, 30, 0, 0, 0]:
                    return [request[0], 0];
                case [5, 0, 1, 2]:
                    return [5, 1, 1, .. BitConverter.GetBytes(DpId)];
                case [5, 0, 2, 8, 0, 0, 0, 0, 4, 0, 0, 0, 0x50]:
                    return [5, 2, 1];
                case [5, 0, 1, 6]:
                    StatusReads++;
                    return [5, 1, 1, 0, 0, 0, (byte)(Ready ? 0xf0 : 0)];
                case [5, 0, 3, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _, 15]:
                    return [5, 3, 1, .. Read(BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(9)), 4)];
                case [5, 0, 2, 1, 0x52, 0, 0, 0x23, 5, _, _, _, _]:
                    _address = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(9));
                    return [5, 2, 1];
                case [6, 0, var low, var high, 15] when _address is uint address:
                    _address = null;
                    return [6, low, high, 1, .. Read(address, (low | high << 8) * 4)];
                default:
                    throw new Xunit.Sdk.XunitException("Unexpected DAP command " + Convert.ToHexString(request));
            }
        }
    }

    [Theory]
    [InlineData(64)]
    [InlineData(512)]
    public void SplitsAtBothOneKilobyteBoundariesAndTheNegotiatedPacketLimit(int packetSize)
    {
        var probe = new Probe(packetSize);
        const uint start = Ram + 1020;
        byte[] expected = Enumerable.Range(0, 1040).Select(i => (byte)(i * 17 + i / 256)).ToArray();
        probe.Set(start, expected);
        using var swd = new LyLinkSwd(probe.Exchange, packetSize);
        swd.Attach(Target, Frequency, default);
        byte[] result = new byte[expected.Length];
        swd.ReadWords(start, result, default);
        Assert.Equal(expected, result);
        Assert.Equal((start, 4), probe.Reads[0]);
        Assert.Equal((Ram + 1024, packetSize - 4), probe.Reads[1]);
        Assert.Equal((Ram + 2048, 12), probe.Reads[^1]);
        Assert.Equal(expected.Length, probe.Reads.Sum(r => r.Bytes));
    }

    [Fact]
    public void InvalidOrUnattachedWordReadsNeverReachTheBus()
    {
        var probe = new Probe();
        using var swd = new LyLinkSwd(probe.Exchange, 512);
        Assert.Throws<ArgumentException>(() => swd.ReadWords(Ram, new byte[4], default));
        swd.Attach(Target, Frequency, default);
        Assert.Throws<ArgumentException>(() => swd.ReadWords(Ram + 1, new byte[4], default));
        Assert.Throws<ArgumentException>(() => swd.ReadWords(Ram, new byte[3], default));
        Assert.Throws<ArgumentException>(() => swd.ReadWords(0xfffffffc, new byte[8], default));
        Assert.Empty(probe.Reads);
    }

    [Fact]
    public void RejectsInvalidRamMapsClockAndPacketSizeBeforeConnecting()
    {
        var probe = new Probe();
        using var swd = new LyLinkSwd(probe.Exchange, 512);
        foreach (var target in new[] { Target with { RamStart = Ram + 1 }, Target with { RamSize = 0 },
            Target with { RamStart = 0x3ffff000 }, Target with { RamStart = 0xfffffffc } })
        {
            Assert.False(target.HasRamMap);
            Assert.Throws<InvalidDataException>(() => swd.Attach(target, Frequency, default));
        }
        Assert.True(Target.ContainsRam(Ram + Target.RamSize - 1, 1));
        Assert.False(Target.ContainsRam(Ram + Target.RamSize - 1, 2));
        Assert.False(Target.ContainsRam(0xfffffffc, 8));
        Assert.Throws<ArgumentException>(() => swd.Attach(Target, 123, default));
        using var invalid = new LyLinkSwd(probe.Exchange, 513);
        Assert.Throws<ArgumentException>(() => invalid.Attach(Target, Frequency, default));
        Assert.Equal(0, probe.Connections);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsChangedDebugPortOrCpuIdentityAndDisconnectsExactlyOnce(bool debugPort)
    {
        var probe = new Probe();
        if (debugPort) probe.DpId ^= 2;
        else probe.CpuId ^= 1;
        var swd = new LyLinkSwd(probe.Exchange, 512);
        Assert.Throws<InvalidDataException>(() => swd.Attach(Target, Frequency, default));
        swd.Dispose();
        swd.Dispose();
        Assert.Empty(probe.Reads);
        Assert.Equal(debugPort ? 0 : 1, probe.StatusReads);
        Assert.Equal(1, probe.Disconnects);
    }

    [Fact]
    public void UnreadyDebugDomainHasABoundedTimeoutAndIsReleased()
    {
        var probe = new Probe { Ready = false };
        using (var swd = new LyLinkSwd(probe.Exchange, 512))
            Assert.Throws<TimeoutException>(() => swd.Attach(Target, Frequency, default));
        Assert.Equal(30, probe.StatusReads);
        Assert.Empty(probe.Reads);
        Assert.Equal(1, probe.Disconnects);
    }

    [Fact]
    public void CancellationStopsBeforeConnectOrAtTheNextBlockBoundary()
    {
        using var source = new CancellationTokenSource();
        var probe = new Probe(64) { OnRead = source.Cancel };
        using (var swd = new LyLinkSwd(probe.Exchange, 64))
        {
            Assert.Throws<OperationCanceledException>(() => swd.Attach(Target, Frequency, new CancellationToken(true)));
            Assert.Equal(0, probe.Connections);
            swd.Attach(Target, Frequency, default);
            Assert.Throws<OperationCanceledException>(() => swd.ReadWords(Ram, new byte[256], source.Token));
        }
        Assert.Equal((Ram, 60), Assert.Single(probe.Reads));
        Assert.Equal(1, probe.Disconnects);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(0, 4)]
    [InlineData(0, 7)]
    [InlineData(1, 1)]
    public void TransferFailuresAndShortCountsNeverYieldAPartialSample(int done, int status)
    {
        var probe = new Probe();
        byte[] Exchange(byte[] p) => p[0] == 6 ? [6, (byte)done, 0, (byte)status] : probe.Exchange(p);
        using var swd = new LyLinkSwd(Exchange, 512);
        swd.Attach(Target, Frequency, default);
        Assert.Throws<IOException>(() => swd.ReadWords(Ram, new byte[8], default));
    }

    private static readonly LyLinkSymbol Counter = new("count", Ram, 4, false, ".bss", ValueTypeCode.UInt32);
    private static LyLinkWatchReader Reader(Probe probe, LyLinkFlashSegment[] segments,
        LyLinkWatchVariable[]? variables = null, LyLinkSymbol[]? symbols = null)
    {
        variables ??= [new(Counter, ValueTypeCode.UInt32)];
        var image = new LyLinkElf(symbols ?? variables.Select(v => v.Symbol).ToArray(), segments);
        return new LyLinkWatchReader(Target, image, variables, probe.Exchange, 512);
    }

    [Fact]
    public void VerifiesEveryLoadRangeBeforeReadingAlignedWordsForTheRequestedChannels()
    {
        var probe = new Probe();
        LyLinkFlashSegment[] segments =
        [
            new(Flash + 1, Enumerable.Range(1, 1031).Select(i => (byte)i).ToArray()),
            new(Flash + 0x802, [9, 4, 2, 7, 1])
        ];
        foreach (var segment in segments) probe.Set(segment.Address, segment.Data);
        LyLinkWatchVariable[] variables =
        [
            new(new("wide", Ram + 1020, 8, false, ".bss"), ValueTypeCode.UInt64),
            new(new("delta", Ram + 7, 1, true, ".data"), ValueTypeCode.Int8),
            new(new("value", Ram + 1, 4, false, ".data"), ValueTypeCode.Float32)
        ];
        probe.Set(Ram + 1020, BitConverter.GetBytes(ulong.MaxValue - 1));
        probe.Set(Ram + 7, [0xfe]);
        probe.Set(Ram + 1, BitConverter.GetBytes(3.5f));
        var clock = Stopwatch.StartNew();
        var progress = new List<int>();
        using var reader = Reader(probe, segments, variables);
        Assert.Throws<InvalidOperationException>(() => reader.Poll(clock, 100, default));
        reader.Verify(Frequency, default, progress.Add);
        Assert.Equal(100, progress[^1]);
        Assert.Equal(progress.Distinct().Order(), progress);
        Assert.All(probe.Reads, r => Assert.True(r.Address < Ram));
        Assert.Equal(1040, probe.Reads.Sum(r => r.Bytes));
        probe.Reads.Clear();

        var points = reader.Poll(clock, 100, default).OrderBy(p => p.Channel).ToArray();
        Assert.Equal(new[] { (Ram, 8), (Ram + 1020, 4), (Ram + 1024, 4) }, probe.Reads);
        Assert.Equal(3, points.Length);
        Assert.Equal("wide", points[0].Name);
        Assert.Equal("18446744073709551614", points[0].Text);
        Assert.Equal("FEFFFFFFFFFFFFFF", points[0].Hex);
        Assert.Equal(-2d, points[1].Value);
        Assert.Equal(3.5, points[2].Value);
        Assert.Equal(Ram + 1, points[2].Address);
        Assert.Equal(points[1].Seconds, points[2].Seconds);
        Assert.All(points, p => Assert.False(p.Gap));
    }

    [Fact]
    public void AChangeAtTheEndOfTheSecondLoadRangePreventsAllSramReads()
    {
        var probe = new Probe();
        LyLinkFlashSegment[] segments = [new(Flash, new byte[16]), new(Flash + 0x100, [0, 0, 0, 0, 1])];
        using (var reader = Reader(probe, segments))
        {
            Assert.Throws<InvalidDataException>(() => reader.Verify(Frequency, default));
            Assert.Throws<InvalidOperationException>(() => reader.Poll(Stopwatch.StartNew(), 100, default));
        }
        Assert.Equal(new[] { (Flash, 16), (Flash + 0x100, 8) }, probe.Reads);
        Assert.Equal(1, probe.Disconnects);
    }

    [Theory]
    [InlineData(Flash, 15)]
    [InlineData(Flash - 1, 16)]
    [InlineData(0x081ffff1u, 16)]
    [InlineData(0x40000000u, 16)]
    [InlineData(0xfffffffcu, 16)]
    public void UnsafeOrInsufficientImageRangesAreRejectedBeforeAttaching(uint address, int size)
    {
        var probe = new Probe();
        using var reader = Reader(probe, [new(address, new byte[size])]);
        Assert.Throws<InvalidDataException>(() => reader.Verify(Frequency, default));
        Assert.Equal(0, probe.Connections);
    }

    [Fact]
    public void InvalidChannelTypesAddressesOrForeignSymbolsCannotOpenAWatchSession()
    {
        var probe = new Probe();
        LyLinkFlashSegment[] image = [new(Flash, new byte[16])];
        LyLinkWatchVariable valid = new(Counter, ValueTypeCode.UInt32);
        LyLinkWatchVariable[][] bad =
        [
            [], [valid, valid],
            [new(Counter, ValueTypeCode.Float64)],
            [new(Counter, ValueTypeCode.ASCII)],
            [new(Counter with { Address = Ram + Target.RamSize - 1 }, ValueTypeCode.UInt32)],
            [new(Counter with { Address = 0x40000000 }, ValueTypeCode.UInt32)],
            [new(Counter with { Address = 0xfffffffe }, ValueTypeCode.UInt32)]
        ];
        foreach (var selection in bad)
        {
            using var reader = Reader(probe, image, selection);
            Assert.Throws<InvalidDataException>(() => reader.Verify(Frequency, default));
        }
        using var foreign = Reader(probe, image, [valid], [Counter with { Name = "other" }]);
        Assert.Throws<InvalidDataException>(() => foreign.Verify(Frequency, default));
        Assert.Equal(0, probe.Connections);
    }

    [Fact]
    public void WatchCancellationAtTheEndOfVerificationDoesNotAuthorizePolling()
    {
        var probe = new Probe();
        using var cancellation = new CancellationTokenSource();
        using var reader = Reader(probe, [new(Flash, new byte[16])]);
        Assert.Throws<OperationCanceledException>(() => reader.Verify(Frequency, cancellation.Token, _ => cancellation.Cancel()));
        Assert.Throws<InvalidOperationException>(() => reader.Poll(Stopwatch.StartNew(), 100, default));
        Assert.Equal((Flash, 16), Assert.Single(probe.Reads));
    }

    [Fact]
    public void PollTimeoutRequiresReverificationAndDisposalReleasesTheProbe()
    {
        var probe = new Probe();
        var reader = Reader(probe, [new(Flash, new byte[16])]);
        reader.Verify(Frequency, default);
        probe.OnRead = () => throw new TimeoutException();
        var clock = Stopwatch.StartNew();
        Assert.Throws<TimeoutException>(() => reader.Poll(clock, 100, default));
        Assert.Throws<InvalidOperationException>(() => reader.Poll(clock, 100, default));
        reader.Dispose();
        reader.Dispose();
        Assert.Equal(1, probe.Disconnects);
        Assert.Throws<InvalidOperationException>(() => reader.Poll(clock, 100, default));
    }

    [Fact]
    public void NonfiniteFloatSamplesBreakThePlotAndKeepTheirOriginalBytes()
    {
        var variable = new LyLinkWatchVariable(Counter with { Type = ValueTypeCode.Float32 }, ValueTypeCode.Float32);
        var point = variable.Decode(0, [0, 0, 0xc0, 0x7f], 1, false);
        Assert.True(point.Gap);
        Assert.True(double.IsNaN(point.Value));
        Assert.Equal("0000C07F", point.Hex);
        Assert.Throws<InvalidDataException>(() => variable.Decode(0, [0, 0], 1, false));
    }
}
