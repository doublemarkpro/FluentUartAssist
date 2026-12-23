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

    [Fact]
    public void JFlashPreflightDistinguishesMissingCommanderConnectionOnlyAndProject()
    {
        var options = Options(FlashBackend.JFlash) with { Tool = Save("JFlash.exe", "") };
        Assert.Contains("缺少 JLink.exe", StmSetup.CheckFiles(options, _dir));
        Save("JLink.exe", "");
        Assert.Contains("测试连接", StmSetup.CheckFiles(options with { Config = "" }, _dir));
        Assert.Contains("STM32F103C8", StmSetup.CheckFiles(options, _dir));
        Assert.Contains("重新选择", StmSetup.CheckFiles(options with { Config = options.File }, _dir));
    }

    [Fact]
    public void CubePreflightChecksOnlyTheSelectedBackendsDependencies()
    {
        var options = Options(FlashBackend.CubeStLink);
        Assert.Contains("未找到 STM32_Programmer_CLI.exe", StmSetup.CheckFiles(options, _dir));
        options = options with { Tool = Save("STM32_Programmer_CLI.exe", "") };
        Assert.Contains("缺少 CubeBridge", StmSetup.CheckFiles(options, _dir));
        Assert.Contains("已找到 CubeProgrammer CLI", StmSetup.CheckFiles(options with { Backend = FlashBackend.CubeJLink }, _dir));
        Save("CubeBridge.exe", "");
        Assert.Contains("缺少 CubeProgrammer_API.dll", StmSetup.CheckFiles(options, _dir));
        Save("CubeProgrammer_API.dll", "");
        Assert.Contains("识别接口", StmSetup.CheckFiles(options, _dir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JFlashConnectionUsesOnlyCommanderWithoutAnyImage(bool useProject)
    {
        var o = Options(FlashBackend.JFlash);
        File.Delete(o.Boot);
        File.Delete(o.File);
        o = o with { Model = " stm32f407vg ", Config = useProject ? o.Config : "",
            Slots = useProject ? 2 : -1, File = useProject ? o.File : "", Boot = "", Tool = Save("JFlash.exe", "") };
        Assert.Throws<FileNotFoundException>(() => FlashPlan.Prepare(o, FlashOperation.Identify));
        Save("JLink.exe", "");
        using var plan = FlashPlan.Prepare(o, FlashOperation.Identify);
        Assert.Empty(plan.Blocks);
        var command = Assert.Single(plan.Commands);
        Assert.Equal(MspStep.None, command.Step);
        Assert.Equal("Connect", command.Commander);
        Assert.Null(command.Readback);
        Assert.Equal(new[] { "-Device", useProject ? "STM32F103C8" : "STM32F407VG", "-If", "SWD", "-Speed", "1000",
            "-NoGui", "1", "-ExitOnError", "1", "-SelectEmuBySN", "1234", "-CommandFile" }, command.Arguments);
    }

    [Fact]
    public void ConnectionRequiresValidModelAndDoesNotRelaxProgrammingChecks()
    {
        var o = Options(FlashBackend.JFlash) with { Config = "", Model = "STM32F103C8", Probe = "" };
        using var connection = FlashPlan.Prepare(o, FlashOperation.Identify, true);
        Assert.DoesNotContain("-SelectEmuBySN", connection.Commands.Single().Arguments);
        foreach (string model in new[] { "", "F2806", "STM32F103C8\nExit" })
            Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Model = model }, FlashOperation.Identify, true));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Probe = "X" }, FlashOperation.Identify, true));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Config = Save("bad.jflash","Device=other") }, FlashOperation.Identify, true));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o, FlashOperation.Program, true));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Config = Save("ok.jflash","Device=STM32F103C8"), Boot = "" }, FlashOperation.Program, true));
    }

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
            Assert.Contains("Erase 0x08000000 0x080003FF", erase.Commander);
            Assert.Contains("Erase 0x08004000 0x080043FF", erase.Commander);
            Assert.DoesNotContain("-erasesectors", plan.Commands.SelectMany(c=>c.Arguments));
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
    public void RealStorageMapOverridesGuessesAndPinsSerialNumber()
    {
        var device = StmDevice.Parse("CHIP\tABCD\t1040\tSTM32 demo\t3\nPAGE\t7\t134217728\t1024\nPAGE\t15\t134218752\t2048");
        var o = Options(FlashBackend.CubeStLink) with { Detected=device, Probe="ABCD", Layout=StmLayout.Unset, Address="08000400" };
        using var plan = FlashPlan.Prepare(o,FlashOperation.Program,true);
        Assert.Equal(new[]{"-e","7","15"},plan.Commands[0].Arguments[^3..]);
        Assert.All(plan.Commands,c=>Assert.Contains("sn=ABCD",c.Arguments));
        Assert.Throws<InvalidDataException>(()=>FlashPlan.Prepare(o with { Address="08000C00" },FlashOperation.Program,true));
        Assert.Throws<InvalidDataException>(()=>FlashPlan.Prepare(o with { Probe="0000" },FlashOperation.Program,true));
    }

    [Fact]
    public void ScopeNeverFallsBackToProjectErase()
    {
        var o = Options(FlashBackend.JFlash) with { Slots=0, Layout=StmLayout.Unset };
        using var plan=FlashPlan.Prepare(o,FlashOperation.Program,true);
        Assert.Equal("Erase 0x08004000 0x080043FF",plan.Commands[0].Commander!.Trim());
        Assert.Throws<InvalidDataException>(()=>FlashPlan.Prepare(o with {Address="08004001"},FlashOperation.Program,true));
        Assert.Throws<InvalidDataException>(()=>FlashPlan.Prepare(o with {Address="08000000"},FlashOperation.Program,true));
        Assert.Throws<InvalidDataException>(()=>FlashPlan.Prepare(o with {Config=Save("new.jflash","Device=STM32_UNKNOWN")},FlashOperation.Program,true));
        Assert.Throws<InvalidDataException>(()=>StmDevice.Parse("CHIP\tABCD\t1040\tSTM32\t2\nPAGE\t0\t134217728\t1024\nPAGE\t0\t134218752\t1024"));
    }

    [Fact]
    public void F4RejectsConflictingLayoutAndSkipsHolesInAppHex()
    {
        var o = Options(FlashBackend.JFlash) with
        {
            Config = Save("f4.jflash", "DeviceName=STM32F407VG"),
            Slots = 0,
            File = Save("sparse.hex", MspImage.ToHex([new(0x08010000, [1]), new(0x08040000, [2])], StmFlash.End))
        };
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o, FlashOperation.Program, true));
        using var plan = FlashPlan.Prepare(o with { Layout = StmLayout.Unset }, FlashOperation.Program, true);
        Assert.Equal(new[] { "Erase 0x08010000 0x0801FFFF", "Erase 0x08040000 0x0805FFFF" },
            plan.Commands[0].Commander!.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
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
