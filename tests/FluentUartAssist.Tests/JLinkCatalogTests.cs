using System.Text.Json;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class JLinkCatalogTests
{
    private static readonly JLinkTarget[] Devices = JLinkCatalog.Parse(
        """
        "ST", "STM32L431RC", "Cortex-M4", { {0x08000000, 0x00040000}, {0x1FFF1000, 0x100} }, {0x20000000, 0x8000}
        "ST", "STM32L431CB", "Cortex-M4", {0x08000000, 0x00020000}, {0x20000000, 0x8000}
        "ST", "stm32l431cb", "dummy", {0x08000000, 0x00000000}
        "ST", "STM32L431RC (allow opt. bytes)", "Cortex-M4", {0x08000000, 0x00040000}
        "ST", "STM32H743VI", "Cortex-M7", { {0x08000000, 0x100000}, {0x08100000, 0x100000}, {0x90000000, 0x10000000} }
        "ST", "STM32F103C8", "Cortex-M3", {0x20000000, 0x4000}
        "ST", "STM8L", "Other", {0x08000000, 0x4000}
        "ST", "STM32L4 -If JTAG", "Other", {0x08000000, 0x4000}
        header
        """.Split('\n'));

    [Fact]
    public void CommanderRowsKeepOnlyPlainDevicesAndLabelMultipleBanks()
    {
        Assert.Equal(4, Devices.Length);
        Assert.Equal("Cortex-M3", Devices[0].Detail);
        Assert.Contains("首区 1024 KiB", Devices[1].Detail);
        Assert.Equal(new JLinkTarget("STM32L431CB", "Cortex-M4", 128), Devices[2]);
        Assert.Contains("Flash 256 KiB", Devices[3].Detail);
    }

    [Theory]
    [InlineData("STM32L431")]
    [InlineData(" l431 ")]
    [InlineData("431")]
    public void FamilySearchRanksRecentDevicesWithoutSelectingOne(string query)
    {
        var results = JLinkCatalog.Search(Devices, query, ["STM32H743VI", "STM32L431RC"]);
        Assert.Equal(["STM32L431RC", "STM32L431CB"], results.Select(d => d.Name));
        Assert.True(JLinkCatalog.IsPartial(Devices, query));
    }

    [Fact]
    public void OrderCodeSuggestsTheDeviceButOnlyTheFullCommanderNameIsExact()
    {
        Assert.Equal("STM32L431RC", Assert.Single(JLinkCatalog.Search(Devices, "STM32L431RCT6", [])).Name);
        Assert.True(JLinkCatalog.IsPartial(Devices, "STM32L431RCT6"));
        Assert.False(JLinkCatalog.IsPartial(Devices, "stm32l431rc"));
        Assert.False(JLinkCatalog.IsPartial(Devices, "STM32CUSTOM"));
        Assert.False(JLinkCatalog.IsPartial([], "STM32L431RC"));
    }

    [Fact]
    public void BroadQueryLimitsResultsAfterRanking()
    {
        var devices = Enumerable.Range(0, 80).Select(i => new JLinkTarget($"STM32F{i:000}", "Test", 0)).ToArray();
        Assert.Equal(40, JLinkCatalog.Search(devices, "stm", []).Length);
        Assert.Equal("STM32F079", JLinkCatalog.Search(devices, "", ["STM32F079"])[0].Name);
        Assert.Empty(JLinkCatalog.Search(devices, "L431", []));
    }

    [Fact]
    public async Task ExportRejectsCancellationOrWrongExecutableBeforeLaunch()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => JLinkCatalog.ReadAsync("", new(true)));
        await Assert.ThrowsAsync<FileNotFoundException>(() => JLinkCatalog.ReadAsync("JFlash.exe", default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => JLinkCatalog.ReadAsync(Environment.ProcessPath!, default));
    }

    [Fact]
    public void OlderProfilesDefaultToEmptyHistoryAndNewProfilesRoundTrip()
    {
        var original = JsonSerializer.Deserialize<FlashOptions>("""{"Backend":2,"Model":"STM32L431CB"}""")!;
        Assert.Empty(original.RecentModels);
        var current = original with { RecentModels = ["STM32L431CB", "STM32L431RC"] };
        var restored = JsonSerializer.Deserialize<FlashOptions>(JsonSerializer.Serialize(current))!;
        Assert.Equal(current.Model, restored.Model);
        Assert.Equal(current.RecentModels, restored.RecentModels);
    }

    [Theory]
    [InlineData(true, @"USB\VID_0483&PID_3748\1", "", "", true)]
    [InlineData(true, @"USB\VID_0483&PID_374B&MI_00\1", "WinUSB", "", true)]
    [InlineData(true, @"USB\VID_0483&PID_374B&MI_02\1", "usbser", "ST-LINK COM", false)]
    [InlineData(true, @"USB\VID_0483&PID_DF11\1", "WinUSB", "STM32 DFU", false)]
    [InlineData(false, @"USB\VID_1366&PID_0105&MI_00\1", "jlink", "", true)]
    [InlineData(false, @"USB\VID_1366&PID_0105&MI_01\1", "usbser", "J-Link CDC UART", false)]
    [InlineData(false, @"USB\VID_1366&PID_0105\1", "usbccgp", "USB Composite Device", false)]
    public void ProbeCheckIgnoresOtherUsbFunctions(bool st, string id, string service, string name, bool expected) =>
        Assert.Equal(expected, StmSetup.ProbeInterface(st, id, service, name));
}
