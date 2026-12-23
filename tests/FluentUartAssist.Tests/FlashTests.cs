using System.Text;
using System.Xml.Linq;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class FlashTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private string Save(string name, byte[] bytes)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static FlashOptions Plan(FlashBackend backend, string path, string config = "") =>
        new(backend, "", config, "", "F2806", path, "0x08000000", "", "", 0, 3, 0, -1, true);

    [Fact]
    public void ExtendedHexMergesAdjacentBlocksButKeepsHoles()
    {
        var blocks = FirmwareFile.ParseHex(":020000040001F9\n:020000000102FB\n:0100020003FA\n:0100100004EB\n:00000001FF"u8.ToArray(), 0x100000);
        Assert.Equal(2, blocks.Length);
        Assert.Equal(0x10000, blocks[0].Address);
        Assert.Equal(new byte[] { 1, 2, 3 }, blocks[0].Data);
        Assert.Equal(0x10010, blocks[1].Address);
    }

    [Theory]
    [InlineData(":0100020003FB\n:00000001FF")]
    [InlineData(":0100020003FA")]
    [InlineData(":0100020003FA\n:0100020003FA\n:00000001FF")]
    [InlineData(":00000001FF\n:0100020003FA")]
    [InlineData(":02000004FFFFFC\n:0100020003FA\n:00000001FF")]
    [InlineData(":01000200ZZFA\n:00000001FF")]
    public void RejectsBrokenHex(string hex) =>
        Assert.Throws<InvalidDataException>(() => FirmwareFile.ParseHex(Encoding.ASCII.GetBytes(hex), 0x100000));

    [Fact]
    public void DualSlotRequiresAddressAndRejectsConflictingOverlap()
    {
        var o = Plan(FlashBackend.Msp430, Save("app.bin", [1,2])) with
            { Slots = 2, Boot = Save("boot.bin", [2,3]), Address = "ff00", BootAddress = "ff00" };
        using (var compatible = FlashPlan.Prepare(o with { BootAddress = "ff01" }, FlashOperation.Program, true))
            Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(compatible.Blocks).Data);
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o, FlashOperation.Program, true));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Address = "" }, FlashOperation.Program, true));
        using var plan = FlashPlan.Prepare(o with { Address = "9000" }, FlashOperation.Program, true);
        Assert.Equal(2, plan.Blocks.Length);
        Assert.Throws<IOException>(() => File.OpenWrite(o.Boot));
    }

    private sealed class Memory : IMspMemory
    {
        public readonly byte[] Bytes = Enumerable.Range(0, 1024).Select(i => (byte)i).ToArray();
        public int Writes, Erases;
        public bool Ran, Damage, BadBlank;
        public Action? OnErase;
        public void Erase(int address, int length)
        {
            Assert.Equal(128, length);
            Bytes.AsSpan(address - 0x8000, length).Fill(BadBlank ? (byte)1 : (byte)255);
            Erases++;
            OnErase?.Invoke();
        }
        public void Write(int address, byte[] bytes)
        {
            bytes.CopyTo(Bytes, address - 0x8000);
            if (Damage) Bytes[address - 0x8000] ^= 1;
            Writes++;
        }
        public byte[] Read(int address, int n) => Bytes.AsSpan(address - 0x8000, n).ToArray();
        public void Reset() => Ran = true;
    }

    private static readonly MspDevice Device = new("MSP430TEST", 0x8000, 0x8400, 128, false, "test", 3000);
    private static readonly FlashBlock[] Patch = [new(0x807f, [42, 43]), new(0x8083, [77])];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreservesOtherBytesAndSkipsIdenticalPages(bool fram)
    {
        var target = new Memory();
        var expected = target.Bytes.ToArray();
        expected[127] = 42; expected[128] = 43; expected[131] = 77;
        var device = Device with { Fram = fram };
        MspProgrammer.Apply(target, device, Patch, false, true, _ => { }, default);
        MspProgrammer.Apply(target, device, Patch, true, false, _ => { }, default);
        MspProgrammer.Apply(target, device, Patch, false, false, _ => { }, default);
        Assert.Equal(expected, target.Bytes);
        Assert.Equal(fram ? 0 : 2, target.Erases);
        Assert.Equal(fram ? 1 : 2, target.Writes);
        Assert.True(target.Ran);
    }

    [Fact]
    public void CancelAfterEraseStillRestoresSector()
    {
        using var stop = new CancellationTokenSource();
        var t = new Memory { OnErase = stop.Cancel };
        Assert.Throws<OperationCanceledException>(() => MspProgrammer.Apply(t, Device, Patch, false, true, _ => { }, stop.Token));
        Assert.Equal(1, t.Erases);
        Assert.Equal(1, t.Writes);
        Assert.Equal(42, t.Bytes[127]);
        Assert.Equal(128, t.Bytes[128]);
        Assert.False(t.Ran);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void VerifyOrHardwareFailurePreventsRun(bool verify, bool blank)
    {
        var t = new Memory { BadBlank = blank, Damage = true };
        Assert.Throws<IOException>(() => MspProgrammer.Apply(t, Device, Patch, verify, true, _ => { }, default));
        Assert.False(t.Ran);
        Assert.Equal(verify || blank ? 0 : 1, t.Writes);
    }

    [Theory]
    [InlineData(0x7fff)]
    [InlineData(0x8400)]
    public void OutsideMainMemoryIsNeverErased(int address)
    {
        var t = new Memory();
        Assert.Throws<InvalidDataException>(() => MspProgrammer.Apply(t, Device, [.. Patch, new(address, [1])], false, false, _ => { }, default));
        Assert.Equal(0, t.Erases);
    }

    [Fact]
    public void JFlashUsesSelectedSectorsAndExplicitVerifyWithoutAuto()
    {
        var o = Plan(FlashBackend.JFlash, Save("a b.bin", [0,1]), Save("test.jflash", "ChipName = \"ST STM32F103ZE\""u8.ToArray()));
        using var plan = FlashPlan.Prepare(o, FlashOperation.Program, true);
        Assert.Equal(MspWorkflow.Order, plan.Commands.Select(c => c.Step));
        Assert.Equal("Erase 0x08000000 0x080007FF",plan.Commands[0].Commander!.Trim());
        Assert.Contains("首扇区", plan.Warning);
        Assert.StartsWith("SaveBin",plan.Commands[1].Commander);
        Assert.Contains("-program",plan.Commands[2].Arguments);
        Assert.Contains("-verify",plan.Commands[3].Arguments);
        Assert.Contains("-startapp",plan.Commands[4].Arguments);
        using var verify = FlashPlan.Prepare(o, FlashOperation.Verify, true);
        Assert.Equal("-verify", Assert.Single(verify.Commands).Arguments[^2]);
        Assert.DoesNotContain("-erasesectors", Assert.Single(verify.Commands).Arguments);
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Address = "0" }, FlashOperation.Program, true));
    }

    [Theory]
    [InlineData(FlashBackend.CubeStLink, "port=SWD")]
    [InlineData(FlashBackend.CubeJLink, "port=JLINK")]
    public void CubeVerifyReadsWithoutDownloading(FlashBackend backend, string port)
    {
        var o = Plan(backend, Save("a b.bin", [0,1]));
        using var plan = FlashPlan.Prepare(o with { Layout = StmLayout.Page1K }, FlashOperation.Program, true);
        string[] connect = backend == FlashBackend.CubeStLink ? ["-c", port, "mode=HOTPLUG"] : ["-c", port];
        Assert.Equal([.. connect, "--skipErase", "-d", o.File, "0x08000000"], plan.Commands[2].Arguments);
        using var verify = FlashPlan.Prepare(o, FlashOperation.Verify, true);
        var command = Assert.Single(verify.Commands);
        Assert.Equal([.. connect, "-u", "0x08000000", "0x2"], command.Arguments);
        command.Readback!.Check([0,1]);
        Assert.Throws<IOException>(() => command.Readback.Check([0,2]));
    }

    [Fact]
    public void SerialCheckMatchesOnlyNewRxAcrossUtf8Boundaries()
    {
        var log = new TrafficLog();
        log.Append(Direction.RX, "版本 3"u8);
        var match = new FlashSerialMatch(log.State.LastId, Encoding.UTF8, "版本 3");
        log.Append(Direction.TX, "版本 3"u8);
        log.Append(Direction.RX, "版本 3"u8[..4]);
        Assert.False(match.Check(log));
        log.Append(Direction.RX, "版本 3"u8[4..]);
        Assert.True(match.Check(log));
    }

    [Fact]
    public void SerialOverflowCannotProduceFalsePass()
    {
        var log = new TrafficLog(1);
        var match = new FlashSerialMatch(0, Encoding.UTF8, "ok");
        log.Append(Direction.RX, "test"u8);
        log.Append(Direction.RX, "ok"u8);
        Assert.Throws<IOException>(() => match.Check(log));
    }

    private static byte[] Coff(int address)
    {
        var data = new byte[72];
        data[0] = 0xc2; data[2] = 1; data[18] = 2; data[20] = 0x9d;
        BitConverter.GetBytes(address).CopyTo(data, 30);
        data[38] = 1; data[42] = 70; data[62] = 32;
        return data;
    }

    [Theory]
    [InlineData(C2000Probe.XDS200, "TIXDS2XXUSB", "tixds560")]
    [InlineData(C2000Probe.XDS110, "TIXDS110", "tixds510")]
    [InlineData(C2000Probe.XDS100v2, "TIXDS100v2", "tixds100v2")]
    public void C2000AutomaticConfigurationIsSharedAndTemporary(C2000Probe probe, string connection, string driver)
    {
        foreach (string model in new[] { "F2806", "F28035" })
        {
            var o = Plan(FlashBackend.C2000, Save("sample.out", Coff(0x3F0000)), "obsolete.ccxml")
                with { Model = model, DspProbe = probe };
            using var preview = FlashPlan.Prepare(o, FlashOperation.Preview);
            Assert.Empty(preview.Commands);
            string path;
            using (var plan = FlashPlan.Prepare(o, FlashOperation.Program, true))
            {
                path = plan.Commands.First().Arguments[2];
                Assert.Equal(MspWorkflow.Order, plan.Commands.Select(c => c.Step));
                Assert.All(plan.Commands, c => Assert.Equal(new[] { "-c", path }, c.Arguments[1..3]));
                Assert.Equal(model, C2000Image.CheckTarget(File.ReadAllBytes(path), model));
                var references = XDocument.Load(path).Descendants("instance").Select(x => (string)x.Attribute("href")!).ToArray();
                Assert.Equal($"connections/{connection}_Connection.xml", references[0]);
                Assert.Equal($"drivers/{driver}c28x.xml", references[1]);
                Assert.Equal(model == "F28035" ? 4 : 3, references.Length);
                if (model == "F28035") Assert.Equal($"drivers/{driver}cla.xml", references[2]);
                Assert.Throws<IOException>(() => File.OpenWrite(path));
                Assert.Contains(probe.ToString(), plan.ConnectionInfo);
                Assert.DoesNotContain(o.Config, plan.ConnectionInfo);
            }
            Assert.False(File.Exists(path));
        }
    }

    [Fact]
    public void C2000DefaultsToXds200ButKeepsManualProfilesAndRejectsIncompleteTargets()
    {
        var o = Plan(FlashBackend.C2000, Save("demo.out", Coff(0x3F0000)));
        Assert.Equal(C2000Probe.XDS200, o.EffectiveDspProbe);
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { DspProbe = C2000Probe.Custom }, FlashOperation.Preview));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { DspProbe = (C2000Probe)88 }, FlashOperation.Preview));
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Model = "F28069" }, FlashOperation.Preview));
        var missing = Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(o with { Tool = Save("DSLite.exe", []) }, FlashOperation.Program));
        Assert.Contains("TIXDS2XXUSB_Connection.xml", missing.Message);
        var old = o with { Config = Save("saved.ccxml", "<config><instance href='devices/f2806.xml'/></config>"u8.ToArray()) };
        Assert.Equal(C2000Probe.Custom, old.EffectiveDspProbe);
        Assert.Throws<InvalidDataException>(() => FlashPlan.Prepare(old with { Model = "F28035" }, FlashOperation.Preview));
        using (var plan = FlashPlan.Prepare(old, FlashOperation.Program, true))
            Assert.All(plan.Commands, c => Assert.Equal(old.Config, c.Arguments[2]));
        Assert.True(File.Exists(old.Config));
    }

    [Theory]
    [InlineData("F2806", 0x3f0000, "D")]
    [InlineData("F28035", 0x3e8000, "H")]
    public void C28xUsesWordAddressesAndRestrictsErase(string model, int start, string sector)
    {
        var config = Save("board.ccxml", Encoding.UTF8.GetBytes($"<config><instance href='devices/{model}.xml'/></config>"));
        var o = Plan(FlashBackend.C2000, Save("demo.out", Coff(start)), config) with { Model = model };
        using var plan = FlashPlan.Prepare(o, FlashOperation.Program, true);
        Assert.Equal(MspWorkflow.Order, plan.Commands.Select(c => c.Step));
        Assert.Contains($"FlashSector{sector}=1", plan.Commands[0].Arguments);
        Assert.Contains("FlashSectorA=0", plan.Commands[0].Arguments);
        Assert.Contains("Erase", plan.Commands[0].Arguments);
        Assert.Equal(start, plan.Commands[1].Readback!.Address);
        Assert.Contains("-f", plan.Commands[2].Arguments);
        Assert.Contains("FlashOperations=Program, Verify", plan.Commands[2].Arguments);
        Assert.Contains("-v", plan.Commands[3].Arguments);
        Assert.Contains("-u", plan.Commands[4].Arguments);
        using var check = FlashPlan.Prepare(o, FlashOperation.Verify, true);
        Assert.DoesNotContain("-f", Assert.Single(check.Commands).Arguments);
        Assert.DoesNotContain("-u", Assert.Single(check.Commands).Arguments);
    }

    [Fact]
    public void EabiUsesByteCountAndWordAddress()
    {
        var data = new byte[88];
        data[0]=127; data[1]=69; data[2]=76; data[3]=70; data[4]=1; data[5]=1;
        data[16]=2; data[18]=141; data[28]=52; data[42]=32; data[44]=1;
        data[52]=1; data[56]=84; data[65]=0x40; data[66]=0x3f; data[68]=4;
        var info = C2000Image.Parse(data,"F28035");
        Assert.Equal("B", info.Sectors);
        Assert.Equal(2, info.WordCount);
    }

    [Fact]
    public void RejectCrossFamilyAndCsm()
    {
        Assert.Throws<InvalidDataException>(() => C2000Image.CheckTarget("<root><instance href='devices/f28069.xml'/></root>"u8.ToArray(), "F2806"));
        Assert.Throws<InvalidDataException>(() => C2000Image.Parse(Coff(0x3e8000), "F2806"));
        Assert.Throws<InvalidDataException>(() => C2000Image.Parse(Coff(0x3f7ff8), "F28035"));
        Assert.Throws<InvalidDataException>(() => C2000Image.Parse(Coff(0x3f8000), "F2806"));
    }
}
