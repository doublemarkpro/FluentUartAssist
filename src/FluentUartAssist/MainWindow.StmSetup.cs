using System.Management;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private int _stmCheck;

    private static string StConnectionNote(StLinkMode mode) => mode switch
    {
        StLinkMode.Normal => "正常连接会复位并暂停芯片",
        StLinkMode.UnderReset => "Under Reset 需接 NRST，会复位芯片",
        _ => "热连接识别时不主动复位"
    };

    private string StConnectionHint() =>
        "安装 STM32CubeProgrammer x64 和 ST-LINK 驱动，选择 bin 目录中的 CLI。无需 ST-LINK Utility。" +
        StConnectionNote((StLinkMode)StModeSettings.SelectedIndex) + "。手动频率取调试器支持且不超过上限的最高档，自动沿用工具默认值。";

    private void SetStConnection(int mode, int rate)
    {
        StModeSettings.SelectedIndex = StModeQuick.SelectedIndex = mode;
        StRateSettings.SelectedIndex = StRateQuick.SelectedIndex = rate;
        if (_flashKind == FlashBackend.CubeStLink)
            ToolTipService.SetToolTip(FlashId, StConnectionNote((StLinkMode)mode));
    }

    private void ChangeStConnection(object sender, SelectionChangedEventArgs args)
    {
        if (_flashUpdating || _flashTask != null || _flashKind != FlashBackend.CubeStLink ||
            sender is not ComboBox { SelectedIndex: >= 0 } source) return;
        _flashUpdating = true;
        try
        {
            SetStConnection(source == StModeQuick ? source.SelectedIndex : StModeSettings.SelectedIndex,
                source == StRateQuick ? source.SelectedIndex : StRateSettings.SelectedIndex);
            FlashHint.Text = StConnectionHint();
        }
        finally { _flashUpdating = false; }
        ClearStmCheck();
        RefreshFlash();
        SaveFlashProfiles();
    }

    private void ClearStmCheck()
    {
        _stmCheck++;
        StmCheckResult.Visibility = Visibility.Collapsed;
        CheckStmSetup.IsEnabled = true;
    }

    private async void InspectStmSetup(object sender, RoutedEventArgs args)
    {
        if (_flashTask != null || _flashUpdating || IsMsp || IsDsp) return;
        var options = CurrentFlash();
        int stamp = ++_stmCheck;
        CheckStmSetup.IsEnabled = false;
        StmFiles.Text = "正在检查本机工具和 USB 设备…";
        StmUsb.Text = "";
        StmCheckResult.Visibility = Visibility.Visible;
        try
        {
            string files;
            try { files = await Task.Run(() => StmSetup.CheckFiles(options, AppContext.BaseDirectory)); }
            catch (Exception e) { files = "工具或工程检查失败。" + e.Message; }
            if (_closed || stamp != _stmCheck) return;
            StmFiles.Text = files;
            string usb = await Task.Run(() => ProbeStatus(options.Backend == FlashBackend.CubeStLink));
            if (!_closed && stamp == _stmCheck) StmUsb.Text = usb;
        }
        catch (Exception)
        {
            if (!_closed && stamp == _stmCheck)
                StmUsb.Text = "无法查询 Windows USB 设备，请在设备管理器中检查调试器和驱动。";
        }
        finally
        {
            if (!_closed && stamp == _stmCheck) CheckStmSetup.IsEnabled = true;
        }
    }

    private static string ProbeStatus(bool st)
    {
        string probe = st ? "ST-LINK" : "J-Link";
        string vid = st ? "0483" : "1366";
        using var searcher = new ManagementObjectSearcher(
            $"SELECT Name, PNPDeviceID, Service, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB%VID_{vid}%'");
        using var devices = searcher.Get();
        var states = new List<string>();
        foreach (ManagementObject device in devices)
        using (device)
        {
            if (!StmSetup.ProbeInterface(st, device["PNPDeviceID"] as string ?? "",
                    device["Service"] as string ?? "", device["Name"] as string ?? "")) continue;
            if (device["ConfigManagerErrorCode"] is not uint code) states.Add("状态未知");
            else states.Add(code == 0 ? "已枚举" : $"设备错误 {code}");
        }
        return states.Count == 0
            ? $"Windows 未发现已知的 {probe} 调试接口。请检查 USB 线和驱动，重新插拔后再试。"
            : $"{probe} USB 接口  ·  {string.Join("、", states)}。仅检查设备枚举，尚未测试 SWD 或授权。";
    }
}
