using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class MspWorkflowTests
{
    private static readonly MspDevice Part = new("MSP430TEST", 0x4000, 0x4400, 128, false, "test", 3000);
    private static readonly FlashBlock[] Sparse = [new(0x4001, [0x50]), new(0x4004, [0x61]), new(0x4201, [0x71])];
    private sealed class Fake : IMspMemory
    {
        public readonly byte[] Bytes = Enumerable.Repeat((byte)0xAA, 1024).ToArray();
        public readonly List<int> Erased = [];
        public int Writes, Resets, Mains;
        public bool Corrupt;
        public Action? OnErase;
        public void Erase(int a, int length)
        {
            Assert.Equal(128, length);
            Erased.Add(a);
            Bytes.AsSpan(a - Part.Start, length).Fill(255);
            OnErase?.Invoke();
        }
        public void EraseMain(int a, int length)
        {
            Assert.Equal(Part.Start, a);
            Assert.Equal(Bytes.Length, length);
            Array.Fill(Bytes, (byte)255);
            Mains++;
        }
        public byte[] Read(int a, int n)
        {
            Assert.Equal(0, (a | n) & 1);
            return Bytes.AsSpan(a - Part.Start, n).ToArray();
        }
        public void Write(int a, byte[] b)
        {
            Assert.Equal(0, (a | b.Length) & 1);
            Writes++;
            b.CopyTo(Bytes, a - Part.Start);
            if (Corrupt) Bytes[a - Part.Start] ^= 1;
        }
        public void Reset() => Resets++;
    }

    private static MspWorkflow Flow(MspStep steps, MspScope scope = MspScope.Image) =>
        MspWorkflow.Create(steps, scope, "4000", "407F");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllFiveStepsReportInOrderAndKeepHoles(bool fram)
    {
        var t = new Fake();
        var progress = new List<MspProgress>();
        Flow(MspStep.All).Execute(t, Part with { Fram = fram }, Sparse, progress.Add, default);
        Assert.Equal(MspWorkflow.Order, progress.Where(p => p.Percent == 100).Select(p => p.Step));
        Assert.Equal(MspWorkflow.Order, progress.Where(p => p.Percent == 0).Select(p => p.Step));
        Assert.Equal(fram ? 0 : 2, t.Erased.Count);
        Assert.Equal(1, t.Resets);
        Assert.Equal(0x50, t.Bytes[1]);
        Assert.Equal(0x61, t.Bytes[4]);
        Assert.Equal(0x71, t.Bytes[513]);
        Assert.Equal(1021, t.Bytes.Count(b => b == 0xaa));
    }

    [Fact]
    public void WriteDoesNotEraseAndChecksLastPageBeforeFirstWrite()
    {
        var t = new Fake();
        t.Bytes[1] = t.Bytes[4] = 255;
        t.Bytes[513] = 0;
        Assert.Throws<IOException>(() => Flow(MspStep.Write).Execute(t, Part, Sparse, _ => { }, default));
        Assert.Equal(0, t.Writes);
        Assert.Empty(t.Erased);
        t.Bytes[513] = 255;
        Flow(MspStep.Write).Execute(t, Part, Sparse, _ => { }, default);
        Assert.Equal(3, t.Writes);
        Assert.Empty(t.Erased);
        Assert.Equal(0, t.Resets);
        Flow(MspStep.Verify).Execute(t, Part, Sparse, _ => { }, default);
        Flow(MspStep.Write).Execute(t, Part, Sparse, _ => { }, default);
        Assert.Equal(3, t.Writes);
    }

    [Theory]
    [InlineData(MspStep.None)]
    [InlineData(MspStep.Write | MspStep.Reset)]
    [InlineData(MspStep.Erase | MspStep.Reset)]
    public void InvalidCombinationRejectedBeforeConnect(MspStep selection) =>
        Assert.Throws<InvalidDataException>(() => Flow(selection));

    [Fact]
    public void ResetAloneIgnoresInvalidCustomRangeAndEmptySlots()
    {
        var t = new Fake();
        var f = MspWorkflow.Create(MspStep.Reset, MspScope.Custom, "", "");
        Assert.False(f.NeedsImage);
        f.Execute(t, Part, [], _ => { }, default);
        Assert.Equal(1, t.Resets);
        Assert.Equal(0, t.Writes);
    }

    [Fact]
    public void StopAfterEraseFirstRestoresNeighbors()
    {
        using var stop = new CancellationTokenSource();
        var t = new Fake { OnErase = stop.Cancel };
        Assert.Throws<OperationCanceledException>(() => Flow(MspStep.All).Execute(t, Part, Sparse, _ => { }, stop.Token));
        Assert.Equal(0xaa, t.Bytes[0]);
        Assert.Equal(255, t.Bytes[1]);
        Assert.Equal(0xaa, t.Bytes[513]);
        Assert.Single(t.Erased);
        Assert.Equal(0, t.Resets);
    }

    [Fact]
    public void VerifyFailureNeverRuns()
    {
        var t = new Fake { Corrupt = true };
        Array.Fill(t.Bytes, (byte)255);
        Assert.Throws<IOException>(() => Flow(MspStep.Write | MspStep.Verify | MspStep.Reset)
            .Execute(t, Part, [new(0x4000,[1,2])], _ => { }, default));
        Assert.Equal(0, t.Resets);
    }

    [Theory]
    [InlineData(MspScope.Main)]
    [InlineData(MspScope.Custom)]
    public void ExplicitRangeSupportsBlankAndEraseWithoutFirmware(MspScope scope)
    {
        var t = new Fake();
        Assert.Throws<IOException>(() => Flow(MspStep.Blank,scope).Execute(t, Part, [], _ => { }, default));
        var flow = Flow(MspStep.Erase | MspStep.Blank,scope);
        Assert.False(flow.NeedsImage);
        flow.Execute(t, Part, [], _ => { }, default);
        Assert.Equal(scope == MspScope.Main ? 1 : 0, t.Mains);
        Assert.Equal(scope == MspScope.Main ? 1024 : 128, t.Bytes.Count(b => b == 255));
    }

    [Fact]
    public void CustomRangeRequiresAlignmentAndImageContainment()
    {
        var t = new Fake();
        Assert.Throws<InvalidDataException>(() => Flow(MspStep.All,MspScope.Custom).Execute(t, Part, Sparse, _ => { }, default));
        var f = MspWorkflow.Create(MspStep.Erase, MspScope.Custom, "4001", "4003");
        Assert.Throws<InvalidDataException>(() => f.Execute(t, Part, [], _ => { }, default));
        Assert.Empty(t.Erased);
        f.Execute(t, Part with { Fram = true }, [], _ => { }, default);
        Assert.Equal(new byte[] { 170, 255, 255, 255, 170 }, MspWorkflow.Read(t, Part, 0x4000, 0x4005, default));
    }

    [Fact]
    public void HexExportUsesExtendedAddressesAndPreservesSparseRegions()
    {
        FlashBlock[] data = [new(0xfffe,[1,2,3,4]), new(0x20000,[7,8,9])];
        var hex = Encoding.ASCII.GetBytes(MspImage.ToHex(data));
        var actual = FirmwareFile.ParseHex(hex, MspImage.Limit);
        Assert.Equal(2, actual.Length);
        Assert.Equal(0xfffe, actual[0].Address);
        Assert.Equal(data[0].Data, actual[0].Data);
        Assert.Equal(0x20000, actual[1].Address);
        Assert.Equal(data[1].Data, actual[1].Data);
    }
}
