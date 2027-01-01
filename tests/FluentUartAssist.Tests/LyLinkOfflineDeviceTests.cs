using FluentUartAssist.Core;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkOfflineDeviceTests
{
    private const string Serial = "FB123456", Job = "控制板:1";
    private const string Idle = "target_status=idle target_model=STM32 F4 busy=0 pending=0 size=123 done=0";
    private static byte[] Info(string value) => [0, checked((byte)Encoding.UTF8.GetByteCount(value)), .. Encoding.UTF8.GetBytes(value)];
    private static byte[] Text(string value) => [0x80, .. Info(value)];

    private sealed class Probe
    {
        public string Identity = Serial;
        public string Version = "1.4.93";
        public string Fields = $"Job Name: {Job}\nRemaining: 3\nSuccess: 17\nExtra: 未知";
        public string State = Idle;
        public string Model = "STM32F407";
        public bool Wifi, Tripped;
        public Func<byte[]> Ack = () => [0x80, 0, 1];
        public List<string> Requests { get; } = [];
        public int Submissions => Requests.Count(c => c == "8061");
        public byte[] Exchange(byte[] request)
        {
            string key = Convert.ToHexString(request);
            Requests.Add(key);
            return key switch
            {
                "0003" => Info(Identity),
                "0002" => Info("LY-Link"),
                "0009" => Info(Version),
                "8060" => Text(Fields),
                "8061" => Ack(),
                "8062" => Text(State),
                "806605" => [0x80, 0, 5, 0, 255, (byte)(Wifi ? 4 : 0), 0, 0],
                "8045" => [0x80, 0, 1, (byte)(Tripped ? 2 : 1), .. new byte[12]],
                "80774C594A31" => [0x80, 0, 0, 1, .. BitConverter.GetBytes(0x2BA01477),
                    .. BitConverter.GetBytes(0x410FC241), .. new byte[8], .. Encoding.ASCII.GetBytes(Model.PadRight(32))],
                _ => throw new NotSupportedException("Unexpected command " + key)
            };
        }
        public LyLinkOfflineDevice Prepare(bool execute = true) =>
            LyLinkOfflineDevice.Prepare(new(Exchange), Serial, execute, true);
    }

    [Fact]
    public void InventoryOnlyReadsInformationAndDoesNotTouchSwdOrAdvanceAnyCounter()
    {
        var probe = new Probe();
        var client = new LyLinkClient(probe.Exchange);
        var before = client.ReadMaintenance(Serial);
        Assert.Equal(new[] { "0003", "0002", "0009", "8060" }, probe.Requests);
        Assert.Equal("LY-Link", before.Product);
        Assert.Equal("1.4.93", before.Firmware);
        Assert.Equal(Job, before.Fields["Job Name"]);
        Assert.Equal("未知", before.Fields["Extra"]);
        probe.Fields = "Heading\r\nJob Name: 控制板:1\r\nRemaining:2\r\n Success :17\nFailure: 1\nEmpty:\0";
        var after = client.ReadMaintenance(Serial);
        Assert.Collection(before.Compare(after),
            c => Assert.Equal(new LyLinkMaintenanceChange("Remaining", "3", "2"), c),
            c => Assert.Equal(new LyLinkMaintenanceChange("Extra", "未知", null), c),
            c => Assert.Equal(new LyLinkMaintenanceChange("Failure", null, "1"), c),
            c => Assert.Equal(new LyLinkMaintenanceChange("Empty", null, ""), c));
        Assert.Empty(after.Compare(after));
        Assert.Throws<InvalidOperationException>(() => before.Compare(new("other", "a", "b", default, after.Fields)));
        Assert.Throws<InvalidOperationException>(() => before.Compare(new(Serial, "a", "b", default, new Dictionary<string, string>())));
        probe.Identity = "Other";
        Assert.Throws<InvalidOperationException>(() => client.ReadMaintenance(Serial));
        Assert.Equal(0, probe.Submissions);
    }

    [Fact]
    public void StatusHonorsReplyLengthAndRejectsPartialOrAmbiguousValues()
    {
        var packet = Text("a:" + new string('b', 253));
        var client = new LyLinkClient(_ => packet);
        Assert.Equal(253, client.ReadOfflineStatus()["a"].Length);
        packet = [.. Text("name:1"), .. "\nname:2"u8];
        Assert.Equal("1", client.ReadOfflineStatus()["name"]);
        foreach (byte[] bad in new byte[][] { [], [0x80, 0], [0x80, 0, 4, 1], [0x80, 0, 3, 65, 58, 0xff],
            Text(""), Text("no fields"), Text(":1"), Text("x:1\0y:2"), Text("x:1\n x :2") })
        {
            packet = bad;
            Assert.Throws<InvalidDataException>(() => client.ReadOfflineStatus());
        }
        packet = [0x80, 3];
        Assert.Throws<NotSupportedException>(() => client.ReadOfflineStatus());
        packet = [0x80, 0xfe];
        Assert.Throws<InvalidOperationException>(() => client.ReadOfflineStatus());
    }

    [Fact]
    public void ProgressHandlesMessageSpacesAndMissingFlagsNeverImplyIdle()
    {
        var client = new LyLinkClient(_ => Text("target_status=running target_msg=writing boot: 42 % target_model=F4 V1 " +
            "busy=1 pending=0 size=100 done=42\nunknown=3"));
        Assert.Equal(new LyLinkOfflineProgress("running", "writing boot: 42 %", "F4 V1", true, false, 100, 42),
            client.ReadOfflineProgress());
        Assert.False(LyLinkOfflineProgress.Parse("target_status=done").Idle);
        foreach (string bad in new[] { "busy=0", "target_status=", Idle + " done=3", "target_status=run busy=no",
            "target_status=run size=-1", "target_status=done done=4294967296" })
            Assert.Throws<InvalidDataException>(() => LyLinkOfflineProgress.Parse(bad));
    }

    [Fact]
    public void QueueOnceAndIgnoreAnOldDoneEvenIfPendingWasObserved()
    {
        var probe = new Probe { State = "target_status=done busy=0 pending=0 size=3 done=3" };
        var approval = probe.Prepare();
        Assert.Equal(0, probe.Submissions);
        Assert.True(approval.Execute(Job));
        Assert.Throws<InvalidOperationException>(() => approval.Execute(Job));
        Assert.Equal(1, probe.Submissions);
        var run = new LyLinkOfflineRun(approval.Progress);
        Assert.Equal(LyLinkOfflineOutcome.Waiting, run.Observe(approval.Progress with { Pending = true }));
        Assert.Equal(LyLinkOfflineOutcome.Waiting, run.Observe(approval.Progress));
        Assert.Equal(LyLinkOfflineOutcome.Waiting, run.Observe(approval.Progress with { Busy = true, Done = 2 }));
        Assert.Equal(LyLinkOfflineOutcome.Completed, run.Observe(approval.Progress));
        Assert.Equal(LyLinkOfflineOutcome.Completed, run.Observe(approval.Progress with { Status = "failed" }));
    }

    [Fact]
    public void InvalidTerminalCountersAreNotSuccessAndFailureDoesNotRetry()
    {
        var current = LyLinkOfflineProgress.Parse(Idle);
        Assert.Equal(LyLinkOfflineOutcome.Unknown, new LyLinkOfflineRun(current).Observe(current with { Status = "done", Done = 7 }));
        Assert.Equal(LyLinkOfflineOutcome.Failed, new LyLinkOfflineRun(current).Observe(current with { Status = "error" }));
        var probe = new Probe { Ack = () => [0x80, 0, 0] };
        var rejected = probe.Prepare();
        Assert.False(rejected.Execute(Job));
        Assert.Throws<InvalidOperationException>(() => rejected.Execute(Job));
        Assert.Equal(1, probe.Submissions);
        probe.Ack = () => throw new TimeoutException();
        var unknown = probe.Prepare();
        Assert.Throws<TimeoutException>(() => unknown.Execute(Job));
        Assert.True(unknown.Attempted);
        Assert.Throws<InvalidOperationException>(() => unknown.Execute(Job));
        Assert.Equal(2, probe.Submissions);
    }

    [Fact]
    public void ChangedEndpointTaskOrCounterCannotReuseAPreview()
    {
        foreach (var change in new Action<Probe>[] { p => p.Identity = "other", p => p.Model = "STM32F103",
            p => p.Version = "1.5.0", p => p.Fields += "\nNew:1", p => p.Fields = p.Fields.Replace("17", "18"),
            p => p.Wifi = true, p => p.Tripped = true, p => p.State = "target_status=running busy=1 pending=0",
            p => p.State = "target_status=done busy=0", p => p.State = "target_status=idle busy=0 pending=1" })
        {
            var probe = new Probe();
            var preview = probe.Prepare();
            change(probe);
            Assert.Throws<InvalidOperationException>(() => preview.Execute(Job));
            Assert.Equal(0, probe.Submissions);
            Assert.False(preview.Attempted);
        }
    }

    [Fact]
    public void NoExecutionWhenTaskNameIsUnconfirmedOrLimitIsExhausted()
    {
        var probe = new Probe();
        Assert.Throws<InvalidOperationException>(() => probe.Prepare().Execute("未知"));
        Assert.Throws<InvalidOperationException>(() => probe.Prepare(false).Execute(Job));
        foreach (var fields in new[] { $"Job: {Job}\nRemaining: 0", $"Model: {Job}", $"Job: {Job}\nTask: other" })
        {
            probe.Fields = fields;
            Assert.Throws<InvalidOperationException>(() => probe.Prepare().Execute(Job));
        }
        Assert.Equal(0, probe.Submissions);
    }

    [Fact]
    public void VolumeRequiresUniquePhysicalDiskAndCanonicalGuidPath()
    {
        const string instance = @"USBSTOR\DISK&VEN_LYLINK\1234";
        var volume = new LyLinkOfflineVolume(Serial, instance, 4, 1, @"F:\", @"\\?\Volume{ef966199-b7fe-4f64-baf6-0abfafa604fd}\");
        LyLinkOfflineVolume Select(params LyLinkOfflineVolume[] volumes) =>
            LyLinkOfflineVolume.Unique(Serial, instance, 4, volumes);
        Assert.Equal(volume, Select(volume, volume with { Disk = 2 }));
        Assert.Throws<IOException>(() => Select(volume, volume with { Drive = @"G:\" }));
        Assert.Throws<IOException>(() => Select(volume with { Disk = 7 }));
        Assert.Throws<IOException>(() => Select(volume with { Serial = "Other" }));
        Assert.Throws<IOException>(() => Select(volume with { DiskInstance = instance + "x" }));
        Assert.Throws<IOException>(() => Select(volume with { Drive = @"C:\Elsewhere\" }));
        Assert.Throws<IOException>(() => Select(volume with { Volume = @"\\?\Volume{bad}\" }));
        Assert.Throws<IOException>(() => Select(volume with { Volume = @"F:\" }));
    }

    [Fact]
    public void DeploymentUsesOnlyTrustedPreviewBytesAndNeverEnablesAutomaticContact()
    {
        const int header = 144, algorithm = 56;
        var bytes = new byte[header + algorithm + 4];
        void Write(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        "LYJ1"u8.CopyTo(bytes);
        Write(4, 0x10003);
        Write(8, (uint)bytes.Length);
        Write(16, algorithm);
        Write(20, 0xc09);
        "Mock"u8.CopyTo(bytes.AsSpan(24));
        "UnitTest"u8.CopyTo(bytes.AsSpan(48));
        Write(80, 0x08000000);
        Write(84, 4);
        "2AYL"u8.CopyTo(bytes.AsSpan(header));
        Write(header + 48, 0x08000000);
        Write(header + 52, 0x40000);
        Write(12, LyLinkJob.Checksum(bytes));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".lylink");
        try
        {
            File.WriteAllBytes(path, bytes);
            var original = LyLinkOfflinePackage.Load(path);
            var expected = bytes.ToArray();
            Write(20, 0xc49);
            Write(12, LyLinkJob.Checksum(bytes));
            File.WriteAllBytes(path, bytes);
            var automatic = LyLinkOfflinePackage.Load(path);
            Assert.True(automatic.Job.AutoFlash);
            Assert.Throws<InvalidOperationException>(() => { automatic.CheckedBytes(); });
            Assert.Equal(expected, original.CheckedBytes().ToArray());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), original.Digest);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Assert.Throws<InvalidDataException>(() => LyLinkOfflinePackage.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LocalInventoryAndObservationCannotSilentlyFollowAWirelessPeer()
    {
        var probe = new Probe();
        var client = new LyLinkClient(probe.Exchange);
        Assert.Equal(Serial, client.ReadLocalOffline(Serial).Serial);
        Assert.DoesNotContain("80774C594A31", probe.Requests);
        var preview = probe.Prepare();
        Assert.Equal("idle", preview.Poll().Status);
        probe.Wifi = true;
        Assert.Throws<InvalidOperationException>(() => preview.Poll());
        Assert.Throws<InvalidOperationException>(() => client.ReadLocalOffline(Serial));
        Assert.Equal(0, probe.Submissions);
    }
}
