using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class VendorFlashTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Save(string name, string text)
    {
        string file = Path.Combine(_dir, name);
        File.WriteAllText(file, text);
        return file;
    }

    private FlashOptions Options(FlashBackend backend) => new(backend, "",
        Save("test.jflash", "DeviceName=STM32F103C8"), "1234", "",
        Save("my app.bin", "app"), "0x08004000",
        Save("boot.hex", MspImage.ToHex([new(StmFlash.Start, [10, 20])], StmFlash.End)),
        "ignored for hex", 2, 0, 0, 0, true) { Layout = StmLayout.Page1K };

    [Theory]
    [InlineData(FlashBackend.JFlash)]
    [InlineData(FlashBackend.CubeStLink)]
    [InlineData(FlashBackend.CubeJLink)]
    public void BothImagesEraseOnceAndVerifyBothBeforeRun(FlashBackend backend)
    {
        var o = Options(backend);
        using var plan = FlashPlan.Prepare(o, FlashOperation.Program, true);
        var erase = Assert.Single(plan.Commands, c => c.Step == MspStep.Erase);
        var writes = plan.Commands.Where(c => c.Step == MspStep.Write).ToArray();
        Assert.Equal(2, writes.Length);
        Assert.True(plan.Commands.IndexOf(erase) < plan.Commands.IndexOf(writes[0]));
        Assert.Equal("BOOT", writes[0].Label);
        Assert.Equal("APP", writes[1].Label);
        Assert.Contains(writes[0].Arguments, a => a.EndsWith(o.Boot));
        Assert.Contains(writes[1].Arguments, a => a.EndsWith("0x08004000"));
        Assert.Equal(2, plan.Commands.Count(c => c.Step == MspStep.Verify));
        Assert.Equal(MspStep.Reset, plan.Commands[^1].Step);
        Assert.DoesNotContain(plan.Commands.SelectMany(c => c.Arguments), a => a.Contains("ignored"));
        if (backend == FlashBackend.JFlash)
        {
            Assert.Contains("-merge" + o.File + ",0x08004000", erase.Arguments);
            Assert.Contains("-erasesectors", erase.Arguments);
        }
        else
        {
            Assert.Equal(new[] { "-e", "0", "16" }, erase.Arguments[^3..]);
            Assert.All(writes, c => Assert.Contains("--skipErase", c.Arguments));
        }
        Assert.Throws<IOException>(() => File.OpenWrite(o.File));
        Assert.Throws<IOException>(() => File.OpenWrite(o.Boot));
    }

    [Theory]
    [InlineData(0, FlashBackend.JFlash)]
    [InlineData(1, FlashBackend.JFlash)]
    [InlineData(0, FlashBackend.CubeStLink)]
    [InlineData(1, FlashBackend.CubeStLink)]
    public void SingleSlotNeverOpensOrProgramsOtherSlot(int slot, FlashBackend backend)
    {
        var o = Options(backend) with { Slots = slot, Steps = MspStep.Write };
        o = slot == 0 ? o with { Boot = "" } : o with { File = "" };
        using var plan = FlashPlan.Prepare(o, FlashOperation.Program, true);
        var command = Assert.Single(plan.Commands);
        Assert.Equal(slot == 0 ? "APP" : "BOOT", command.Label);
        Assert.Equal(MspStep.Write, command.Step);
        Assert.DoesNotContain("-erasesectors", command.Arguments);
    }

    [Theory]
    [InlineData(FlashBackend.JFlash)]
    [InlineData(FlashBackend.CubeStLink)]
    public void RejectOverlapBeforeOpeningProbe(FlashBackend backend)
    {
        var o = Options(backend) with { Address = "08000001" };
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o, FlashOperation.Program, true));
        using var unlocked = File.OpenWrite(o.Boot);
    }

    [Fact]
    public void IndependentResetDoesNotLoadStaleFiles()
    {
        var o = Options(FlashBackend.CubeStLink) with { Slots = -1, File = "", Boot = "", Steps = MspStep.Reset };
        using var plan = FlashPlan.Prepare(o, FlashOperation.Program, true);
        Assert.Contains("-rst", Assert.Single(plan.Commands).Arguments);
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Steps = MspStep.Write | MspStep.Reset }, FlashOperation.Program, true));
    }

    [Fact]
    public void UnknownLayoutCannotGuessEraseButCanReadAndPreview()
    {
        var o = Options(FlashBackend.CubeStLink) with { Layout = StmLayout.Unset };
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o, FlashOperation.Program, true));
        using var p = FlashPlan.Prepare(o, FlashOperation.Preview);
        Assert.Empty(p.Commands);
        Assert.Equal(2, p.Blocks.Length);
        using var v = FlashPlan.Prepare(o, FlashOperation.Verify, true);
        Assert.All(v.Commands, c => Assert.Contains("-u", c.Arguments));
        Assert.Throws<IOException>(() => v.Commands[0].Readback!.Check([10]));
        v.Commands[1].Readback!.Check(Encoding.ASCII.GetBytes("app"));
    }

    [Fact]
    public void Stm32HexRoundTripsFullAddressAcross64KBoundary()
    {
        var hex = MspImage.ToHex([new(0x0801FFFF, [10,20])], StmFlash.End);
        Assert.Contains(":020000040801F1", hex);
        Assert.Contains(":020000040802F0", hex);
        var block = Assert.Single(FirmwareFile.ParseHex(Encoding.ASCII.GetBytes(hex), StmFlash.End));
        Assert.Equal(0x0801FFFF, block.Address);
        Assert.Equal(new byte[] { 10,20 }, block.Data);
    }

    [Fact]
    public void SparseSegmentsAndMixedSectorsRespectBoundaries()
    {
        int a = StmFlash.Start;
        Assert.Equal(new[] { 0, 3, 4, 5, 11 }, StmFlash.Sectors(StmLayout.Mixed16,
            [new(a, [1]), new(a + 65535, [1,2]), new(a + 131072, [1]), new(a + 1048575, [2])]));
        Assert.Throws<InvalidDataException>(() => StmFlash.Sectors(StmLayout.Mixed16, [new(a + 1048576, [2])]));
        Assert.Equal(new[] { 3, 4 }, StmFlash.Sectors(StmLayout.Mixed32, [new(a + 131071, [1,2])]));
        Assert.Equal(new[] { 0, 1, 3 }, StmFlash.Sectors(StmLayout.Page2K, [new(a + 2047, [1,2]), new(a + 6144, [3])]));
    }

    [Fact]
    public async Task AFailedCommandNeverTriggersTheNextSlotOrReset()
    {
        using var plan = FlashPlan.Prepare(Options(FlashBackend.CubeStLink), FlashOperation.Program, true);
        var called = new List<FlashCommand>();
        await Assert.ThrowsAsync<IOException>(() => plan.RunStepsAsync(c =>
        {
            called.Add(c);
            if (c.Step == MspStep.Write) throw new IOException("write failed");
            return Task.CompletedTask;
        }, _ => { }, default));
        Assert.Equal("BOOT", called[^1].Label);
        Assert.DoesNotContain(called, c => c.Step == MspStep.Reset);
    }

    [Fact]
    public async Task StopHonoredBetweenVendorCalls()
    {
        using var plan = FlashPlan.Prepare(Options(FlashBackend.JFlash), FlashOperation.Program, true);
        using var stop = new CancellationTokenSource();
        int executed = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => plan.RunStepsAsync(c =>
        {
            executed++;
            stop.Cancel();
            return Task.CompletedTask;
        }, _ => { }, stop.Token));
        Assert.Equal(1, executed);
    }

    [Theory]
    [InlineData("F2806")]
    [InlineData("F28035")]
    public void DspBlankUsesWordAddressesAndRejectsShortReads(string model)
    {
        var c = new FlashReadCheck(0x3f6000, 4, null, 2);
        Assert.Contains("3F6001", Assert.Throws<IOException>(() => c.Check([255,255,0,255])).Message);
        Assert.Throws<IOException>(() => c.Check([255,255]));
        c.Check([255,255,255,255]);
        var o = Options(FlashBackend.C2000) with { Model = model, Steps = MspStep.Reset,
            Config = Save("target.ccxml", $"<config><instance href='devices/{model}.xml'/></config>") };
        using var plan = FlashPlan.Prepare(o, FlashOperation.Program, true);
        Assert.Equal(new[] { "-r","0","-u" }, Assert.Single(plan.Commands).Arguments[^3..]);
    }
}
